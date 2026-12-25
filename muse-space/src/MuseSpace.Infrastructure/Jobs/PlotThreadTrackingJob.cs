using System.Text.Json;
using System.Text.RegularExpressions;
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
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Persistence;
using MuseSpace.Infrastructure.Llm;

namespace MuseSpace.Infrastructure.Jobs;

/// <summary>
/// 伏笔追踪 Hangfire Job（D4-C）。
/// 由章节草稿生成完成后异步触发，亦支持手动 plot-thread-scan。
/// 调用 PlotThreadTrackingAgent，自动写入新线索 + 更新已有线索 + 一条 PlotThread 类目通知建议。
/// </summary>
public sealed class PlotThreadTrackingJob
{
    private const string TaskType = "plot-thread-tracking";

    private readonly IAgentRunner _agentRunner;
    private readonly IPlotThreadRepository _threadRepo;
    private readonly IChapterRepository _chapterRepo;
    private readonly AgentSuggestionAppService _suggestionService;
    private readonly IAgentProgressNotifier _progressNotifier;
    private readonly LlmProviderSelector _selector;
    private readonly MuseSpaceDbContext _db;
    private readonly IFeatureFlagService _featureFlags;
    private readonly ILogger<PlotThreadTrackingJob> _logger;

    public PlotThreadTrackingJob(
        IAgentRunner agentRunner,
        IPlotThreadRepository threadRepo,
        IChapterRepository chapterRepo,
        AgentSuggestionAppService suggestionService,
        IAgentProgressNotifier progressNotifier,
        LlmProviderSelector selector,
        MuseSpaceDbContext db,
        IFeatureFlagService featureFlags,
        ILogger<PlotThreadTrackingJob> logger)
    {
        _agentRunner = agentRunner;
        _threadRepo = threadRepo;
        _chapterRepo = chapterRepo;
        _suggestionService = suggestionService;
        _progressNotifier = progressNotifier;
        _selector = selector;
        _db = db;
        _featureFlags = featureFlags;
        _logger = logger;
    }

    /// <summary>
    /// 扫描指定章节草稿，更新 PlotThread；chapterId=null 时扫描项目全部草稿（取最近 10 章）。
    /// </summary>
    public Task<bool> ExecuteAsync(Guid projectId, Guid? chapterId, Guid? userId)
        => RunForDraftAsync(null, projectId, chapterId, userId);

    internal async Task<bool> RunForDraftAsync(DraftOrigin? origin, Guid projectId, Guid? chapterId, Guid? userId)
    {
        if (!await _featureFlags.IsEnabledAsync(FeatureFlagKeys.AutoPlotThreadTracking, defaultValue: true))
        {
            _logger.LogInformation("[PlotThreadTracking] Skipped by feature flag for project {ProjectId}", projectId);
            return true;
        }
        await ApplyUserLlmPreferenceAsync(userId);
        await _progressNotifier.NotifyStartedAsync(projectId, TaskType);

        try
        {
            // 1. 收集草稿，同时确定当前章节所属批次（OutlineId）及故事链（ChainId）
            string draftText;
            Guid? plantedAnchor = chapterId;
            Guid? currentOutlineId = null;
            Guid? currentChainId = null;

            if (chapterId is not null)
            {
                var ch = await _chapterRepo.GetByIdAsync(projectId, chapterId.Value);
                if (ch is null || string.IsNullOrWhiteSpace(ch.DraftText))
                {
                    await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "章节不存在或暂无草稿");
                    return false;
                }
                if (origin is not null && !origin.Matches(ch, true)) return false;
                draftText = $"【第{ch.Number}章 {ch.Title}】\n{ch.DraftText}";
                currentOutlineId = ch.StoryOutlineId;
                if (currentOutlineId.HasValue)
                {
                    var outline = await _db.StoryOutlines.AsNoTracking()
                        .FirstOrDefaultAsync(o => o.Id == currentOutlineId.Value);
                    currentChainId = outline?.ChainId;
                }
            }
            else
            {
                var all = (await _chapterRepo.GetByProjectAsync(projectId))
                    .Where(c => !string.IsNullOrWhiteSpace(c.DraftText))
                    .OrderByDescending(c => c.Number).Take(10).Reverse().ToList();
                if (all.Count == 0)
                {
                    await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "项目下没有任何草稿");
                    return false;
                }
                draftText = string.Join("\n\n", all.Select(c =>
                    $"【第{c.Number}章 {c.Title}】\n{c.DraftText}"));
            }

            // 2. 当前线索清单
            var formalRows=NativeFirstCaseApproval.IsConfigured
                ? await NativeFirstCaseApproval.SelectedRowsAsync<PlotThread>(_db,"threads",x=>x.Id) : null;
            var formalIds=formalRows?.Select(x=>x.Id).ToHashSet();
            if(formalRows is not null){
                var live=await _db.PlotThreads.AsNoTracking().Where(x=>formalIds!.Contains(x.Id)).ToListAsync();
                if(live.Count!=formalRows.Count || formalRows.Any(p=>!live.Any(x=>x.Id==p.Id && x.StoryProjectId==p.StoryProjectId &&
                    x.OutlineId==p.OutlineId && x.ChainId==p.ChainId && x.Title==p.Title && x.Description==p.Description &&
                    x.Status==p.Status && x.Importance==p.Importance && x.PlantedInChapterId==p.PlantedInChapterId &&
                    x.ResolvedInChapterId==p.ResolvedInChapterId && x.ResolvedInOutlineId==p.ResolvedInOutlineId &&
                    x.Visibility==p.Visibility))) throw new LocalDotHoldException();
            }
            var threads = formalIds is null ? await _threadRepo.GetByProjectAsync(projectId) :
                formalRows!;
            var threadsText = threads.Count == 0
                ? "（暂无）"
                : string.Join("\n", threads.Select(t =>
                    $"- {t.Id} | {t.Title}（{t.Status}, {t.Importance ?? "Medium"}）：{t.Description ?? ""}"));

            var prompt = $$"""
                ## 当前已记录线索

                {{threadsText}}

                ## 待分析草稿

                {{draftText}}
                """;

            await _progressNotifier.NotifyGeneratingAsync(projectId, TaskType);

            var ctx = new AgentRunContext { UserId = userId, ProjectId = projectId };
            LocalDotPhases.PinStructuralAgentContext(ctx, origin);
            var result = await _agentRunner.RunAsync(
                PlotThreadTrackingAgentDefinition.AgentName, prompt, ctx);

            if (!result.Success)
            {
                await _progressNotifier.NotifyFailedAsync(projectId, TaskType,
                    result.ErrorMessage ?? "Agent 执行失败");
                return false;
            }

            var json = result.Output;

            var output = Internal.LlmJsonExtractor.TryDeserialize<TrackingOutput>(json);

            if (output is null)
            {
                _logger.LogWarning("[PlotThreadTracking] Failed to parse output for project {ProjectId}", projectId);
                await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "无法解析 AI 输出");
                return false;
            }

            if (origin is not null && await StagedDerivedPublication.RequiresStagingAsync(_db, origin))
            {
                if (output.NewThreads is null || output.Updates is null ||
                    output.NewThreads.Any(n => string.IsNullOrWhiteSpace(n.Title))) return false;
                // Do not infer ownership or rewrite an existing thread in this narrow path.
                if (output.Updates.Any(u => !Enum.TryParse<ForeshadowingStatus>(u.NewStatus, true, out var status)
                    || !threads.Any(t => t.Id == u.Id && t.OutlineId == origin.OutlineId && t.Status == status))) return false;
                var candidates = output.NewThreads.Select(n => new PlotThread
                {
                    StoryProjectId = origin.ProjectId, Title = n.Title!, Description = n.Description,
                    Importance = string.IsNullOrWhiteSpace(n.Importance) ? "Medium" : n.Importance,
                    Status = ForeshadowingStatus.Introduced, PlantedInChapterId = origin.ChapterId,
                    OutlineId = origin.OutlineId, ChainId = currentChainId, Visibility = PlotThreadVisibility.ThisOutline,
                }).ToList();
                var staged = await StagedDerivedPublication.StageAsync(_db, origin, "threads", candidates);
                if (staged) await _progressNotifier.NotifyDoneAsync(projectId, TaskType, "伏笔候选待采用，尚未发布");
                return staged;
            }

            await using var write = await DraftOutputWrite.BeginAsync(_db, origin, "threads",
                [], requiresStoryText: true);
            if (!write.CanApply) return write.AlreadyApplied;
            int created = 0, updated = 0;

            // 3. 写入新线索
            foreach (var n in output.NewThreads ?? [])
            {
                if (string.IsNullOrWhiteSpace(n.Title)) continue;
                await _threadRepo.AddAsync(new PlotThread
                {
                    StoryProjectId = projectId,
                    Title = n.Title!,
                    Description = n.Description,
                    Importance = string.IsNullOrWhiteSpace(n.Importance) ? "Medium" : n.Importance,
                    Status = ForeshadowingStatus.Introduced,
                    PlantedInChapterId = plantedAnchor,
                    // 作用域：自动从当前章节批次推导，默认 Chain 级
                    OutlineId = currentOutlineId,
                    ChainId = currentChainId,
                    Visibility = PlotThreadVisibility.Chain,
                });
                created++;
            }

            // 4. 更新已有线索
            foreach (var u in output.Updates ?? [])
            {
                if (u.Id == Guid.Empty) continue;
                var item = threads.FirstOrDefault(t => t.Id == u.Id);
                if (item is null) continue;
                if (Enum.TryParse<ForeshadowingStatus>(u.NewStatus, true, out var ns))
                {
                    item.Status = ns;
                    if (ns == ForeshadowingStatus.PaidOff)
                    {
                        if (plantedAnchor is not null)
                            item.ResolvedInChapterId = plantedAnchor;
                        if (currentOutlineId is not null)
                            item.ResolvedInOutlineId = currentOutlineId;
                    }
                    await _threadRepo.UpdateAsync(item);
                    updated++;
                }
            }

            // 5. 写一条通知建议
            if (created + updated > 0 || !string.IsNullOrWhiteSpace(output.Notes))
            {
                var contentJson = JsonSerializer.Serialize(new
                {
                    chapterId,
                    created,
                    updated,
                    notes = output.Notes,
                    output.NewThreads,
                    output.Updates,
                }, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    WriteIndented = false,
                });

                await _suggestionService.CreateAsync(
                    agentRunId: ctx.RunId,
                    storyProjectId: projectId,
                    category: SuggestionCategories.PlotThread,
                    title: $"伏笔追踪：新埋 {created} 条 / 更新 {updated} 条",
                    contentJson: contentJson,
                sourceChapterId: origin?.ChapterId, sourceDraftTaskId: origin?.TaskId, sourceTextHash: origin?.Hash);
            }

            await write.CommitAsync();
            await _progressNotifier.NotifyDoneAsync(projectId, TaskType,
                $"伏笔追踪完成：新增 {created}，更新 {updated}");
            _logger.LogInformation("[PlotThreadTracking] project={ProjectId} created={C} updated={U}",
                projectId, created, updated);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PlotThreadTracking] Unexpected error project={ProjectId}", projectId);
            await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "伏笔追踪失败");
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

    private sealed class TrackingOutput
    {
        public List<NewThreadItem>? NewThreads { get; set; }
        public List<UpdateItem>? Updates { get; set; }
        public string? Notes { get; set; }
    }

    private sealed class NewThreadItem
    {
        public string? Title { get; set; }
        public string? Description { get; set; }
        public string? Importance { get; set; }
    }

    private sealed class UpdateItem
    {
        public Guid Id { get; set; }
        public string? NewStatus { get; set; }
        public string? Reason { get; set; }
    }
}
