using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Domain.Entities;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S2-4 (Order=34): 加载正典事实（状态事实 + 软状态 + 不可变事实）+ 活跃伏笔。
/// </summary>
public sealed class FactContextStep : IDraftPipelineStep
{
    public string Name => "FactContext";
    public int Order => 34;

    private readonly ICanonFactRepository _factRepo;
    private readonly IChapterEventRepository _eventRepo;
    private readonly IChapterRepository _chapterRepo;
    private readonly IPlotThreadRepository _plotThreadRepo;
    private readonly IStoryOutlineRepository _outlineRepo;
    private readonly ILogger<FactContextStep> _logger;

    public FactContextStep(
        ICanonFactRepository factRepo,
        IChapterEventRepository eventRepo,
        IChapterRepository chapterRepo,
        IPlotThreadRepository plotThreadRepo,
        IStoryOutlineRepository outlineRepo,
        ILogger<FactContextStep> logger)
    {
        _factRepo = factRepo;
        _eventRepo = eventRepo;
        _chapterRepo = chapterRepo;
        _plotThreadRepo = plotThreadRepo;
        _outlineRepo = outlineRepo;
        _logger = logger;
    }

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        var contract = context.Contract!;
        var chapters = await _chapterRepo.GetByOutlineAsync(contract.ProjectId, contract.OutlineId, ct);
        var chapterById = chapters.ToDictionary(c => c.Id, c => c);
        var priorChapters = chapters.Where(c => c.Number < contract.ChapterNumber).ToList();
        // ── 获取大纲范围内的活跃事实（按章节号过滤为"已发生"） ──
        var activeFacts = await _factRepo.GetActiveByOutlineAsync(
            contract.ProjectId, contract.OutlineId, ct);
        activeFacts = activeFacts
            .Where(f => f.SourceChapterId is null
                || (chapterById.TryGetValue(f.SourceChapterId.Value, out var source)
                    && source.Number < contract.ChapterNumber
                    && (f.IsLocked || ChapterStoryText.Matches(source, f.SourceTextHash))))
            .ToList();

        var involvedCharIds = contract.RequiredCharacterIds;

        // ── 状态类事实（去重取最新，优先本章角色，上限20） ──
        var stateTypeFacts = activeFacts
            .Where(f => f.IsLocked &&
                (f.FactType is "Relationship" or "Identity" or "LifeStatus" or "WorldState"))
            .GroupBy(f => f.FactKey)
            .Select(g => g
                .OrderByDescending(f => f.SourceChapterId.HasValue
                    && chapterById.TryGetValue(f.SourceChapterId.Value, out var sch) ? sch.Number : 0)
                .First())
            .OrderByDescending(f =>
                (f.SubjectId.HasValue && involvedCharIds.Contains(f.SubjectId.Value)) ||
                (f.ObjectId.HasValue && involvedCharIds.Contains(f.ObjectId.Value)) ? 1 : 0)
            .Take(20)
            .ToList();
        context.PromptVariables["character_states"] = string.Join("\n",
            stateTypeFacts.Select(f => $"[{f.FactType}] {f.FactKey} = {f.FactValue}"));

        // ── 近期软状态（最近3章未锁定事实） ──
        var recentNums = priorChapters
            .OrderByDescending(c => c.Number).Take(3).Select(c => c.Number).ToHashSet();
        var lockedKeys = stateTypeFacts.Select(f => f.FactKey).ToHashSet();
        var softFacts = activeFacts
            .Where(f => !f.IsLocked &&
                (f.FactType is "Relationship" or "Identity" or "LifeStatus" or "WorldState") &&
                f.SourceChapterId.HasValue &&
                chapterById.TryGetValue(f.SourceChapterId.Value, out var sfCh) &&
                recentNums.Contains(sfCh.Number) &&
                !lockedKeys.Contains(f.FactKey))
            .OrderByDescending(f =>
                (f.SubjectId.HasValue && involvedCharIds.Contains(f.SubjectId.Value)) ||
                (f.ObjectId.HasValue && involvedCharIds.Contains(f.ObjectId.Value)) ? 1 : 0)
            .Take(10)
            .Select(f => $"⚠️ 待确认 [{f.FactType}] {f.FactKey} = {f.FactValue}")
            .ToList();
        context.PromptVariables["recent_soft_states"] = string.Join("\n", softFacts);

        // ── 不可变事实（UniqueEvent + 不可逆事件合并） ──
        var immutableFromFacts = activeFacts
            .Where(f => f.IsLocked && f.FactType == "UniqueEvent")
            .OrderByDescending(f => f.SourceChapterId.HasValue
                && chapterById.TryGetValue(f.SourceChapterId.Value, out var sch) ? sch.Number : 0)
            .Take(10)
            .Select(f => $"★ {f.FactKey} 已发生（{f.FactValue}）")
            .ToList();
        var allEvents = await _eventRepo.GetIrreversibleByOutlineAsync(contract.ProjectId, contract.OutlineId, ct);
        var immutableFromEvents = allEvents
            .Where(e => chapterById.TryGetValue(e.ChapterId, out var source)
                && source.Number < contract.ChapterNumber
                && ChapterStoryText.Matches(source, e.SourceTextHash))
            .OrderByDescending(e => chapterById.TryGetValue(e.ChapterId, out var ch) ? ch.Number : 0)
            .Take(10)
            .Select(e =>
            {
                var num = chapterById.TryGetValue(e.ChapterId, out var ch) ? $"第 {ch.Number} 章" : "未知章";
                return $"★ {num} [{e.EventType}] {e.EventText}";
            })
            .ToList();
        context.PromptVariables["immutable_facts"] = string.Join("\n",
            immutableFromFacts.Concat(immutableFromEvents).Distinct().Take(15));

        // ── 活跃伏笔 ──
        var outline = await _outlineRepo.GetByIdAsync(contract.ProjectId, contract.OutlineId, ct);
        var threads = await _plotThreadRepo.GetVisibleToOutlineAsync(
            contract.ProjectId, contract.OutlineId, outline?.ChainId, ct);
        context.PromptVariables["active_plot_threads"] = string.Join("\n",
            threads
                .Where(t => t.PlantedInChapterId is not Guid plantedId
                    || !chapterById.TryGetValue(plantedId, out var planted)
                    || planted.Number <= contract.ChapterNumber)
                .Take(10)
                .Select(t => $"[{t.Importance ?? "Medium"}] {t.Title}：{t.Description ?? ""}"));

        _logger.LogDebug("事实层注入: states={States}, soft={Soft}, immutable={Immut}, threads={Threads}",
            stateTypeFacts.Count, softFacts.Count,
            immutableFromFacts.Count + immutableFromEvents.Count, threads.Count);
        return true;
    }
}
