using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;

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
        var availableFacts = await _factRepo.GetActiveByOutlineAsync(
            contract.ProjectId, contract.OutlineId, ct);
        var activeFacts = availableFacts.Where(f => SourceExclusion(f) is null).ToList();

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
            .ToList();
        context.PromptVariables["recent_soft_states"] = string.Join("\n",
            softFacts.Select(f => $"⚠️ 待确认 [{f.FactType}] {f.FactKey} = {f.FactValue}"));

        // ── 不可变事实（UniqueEvent + 不可逆事件合并） ──
        var immutableFromFacts = activeFacts
            .Where(f => f.IsLocked && f.FactType == "UniqueEvent")
            .OrderByDescending(f => f.SourceChapterId.HasValue
                && chapterById.TryGetValue(f.SourceChapterId.Value, out var sch) ? sch.Number : 0)
            .Take(10)
            .ToList();
        var allEvents = await _eventRepo.GetIrreversibleByOutlineAsync(contract.ProjectId, contract.OutlineId, ct);
        var immutableFromEvents = allEvents
            .Where(e => chapterById.TryGetValue(e.ChapterId, out var source)
                && source.Number < contract.ChapterNumber
                && (e.AuthorManaged == true || ChapterStoryText.Matches(source, e.SourceTextHash)))
            .OrderByDescending(e => chapterById.TryGetValue(e.ChapterId, out var ch) ? ch.Number : 0)
            .Take(10)
            .Select(e =>
            {
                var num = chapterById.TryGetValue(e.ChapterId, out var ch) ? $"第 {ch.Number} 章" : "未知章";
                return $"★ {num} [{e.EventType}] {e.EventText}";
            })
            .ToList();
        context.PromptVariables["immutable_facts"] = string.Join("\n",
            immutableFromFacts.Select(f => $"★ {f.FactKey} 已发生（{f.FactValue}）")
                .Concat(immutableFromEvents).Distinct().Take(15));

        if (contract.GenerationMode == GenerationMode.Original && contract.Disclosures is null)
        {
            // Preserve the original wording (including negation) rather than inventing an equation.
            string? Excerpt(CanonFact fact)
            {
                if (fact.SourceChapterId is not Guid id || !chapterById.TryGetValue(id, out var source) ||
                    !ChapterStoryText.Matches(source, fact.SourceTextHash) ||
                    ChapterStoryText.GetCurrent(source) is not { } text ||
                    string.IsNullOrWhiteSpace(fact.FactKey) || string.IsNullOrWhiteSpace(fact.FactValue))
                    return null;
                var line = text.Split(['。', '！', '？', '!', '?', '.', '\n', '\r'], StringSplitOptions.TrimEntries)
                    .FirstOrDefault(s => s.Length <= 240 && s.Contains(fact.FactKey, StringComparison.Ordinal)
                        && s.Contains(fact.FactValue, StringComparison.Ordinal));
                if (line is null) return null;
                context.OriginalFactIds.Add(fact.Id);
                return $"第 {source.Number} 章原文片段（按原语气理解）「{line}」";
            }

            context.OriginalEvidence["character_states"] = string.Join("\n",
                stateTypeFacts.Select(Excerpt).OfType<string>().Distinct());
            context.OriginalEvidence["immutable_facts"] = string.Join("\n",
                immutableFromFacts.Select(Excerpt).OfType<string>().Concat(immutableFromEvents).Distinct().Take(15));
            // Canon 默认仅评审；作者显式标记写手可见的事实才注入写手。
            var writerFacts = activeFacts.Where(f => f.WriterVisible).Take(20)
                .Select(f => $"[作者标记写手可见][{f.FactType}] {f.FactKey} = {f.FactValue}").ToList();
            // round3 注入预算：写手可见Canon事实总长≤3000字，防约束挤占创作空间
            while (writerFacts.Count > 0 && string.Join("\n", writerFacts).Length > 3000)
                writerFacts.RemoveAt(writerFacts.Count - 1);
            if (writerFacts.Count > 0)
            {
                context.OriginalEvidence["character_states"] = string.Join("\n",
                    new[] { context.OriginalEvidence.GetValueOrDefault("character_states", "") }
                        .Concat(writerFacts).Where(s => !string.IsNullOrWhiteSpace(s)));
                context.Trace?.MaterialNotes.Add($"已注入作者标记写手可见的 Canon 事实 {writerFacts.Count} 条；未标记 Canon 仅供评审。");
            }
        }

        // ── 活跃伏笔 ──
        var outline = await _outlineRepo.GetByIdAsync(contract.ProjectId, contract.OutlineId, ct);
        var threads = await _plotThreadRepo.GetVisibleToOutlineAsync(
            contract.ProjectId, contract.OutlineId, outline?.ChainId, ct);
        var selectedThreads = threads.Where(t => !PlantedLater(t)).Take(10).ToList();
        context.PromptVariables["active_plot_threads"] = string.Join("\n",
            selectedThreads.Select(t => $"[{t.Importance ?? "Medium"}] {t.Title}：{t.Description ?? ""}" +
                (ForeshadowingLifecycle.Annotation(t, contract.ChapterNumber) is { } note ? $" {note}" : "")));
        foreach (var t in selectedThreads)
            if (ForeshadowingLifecycle.Annotation(t, contract.ChapterNumber) is { } note)
                context.ProductionNotes.Add(note);

        // P0-2 节奏预警：全大纲章纲事件标签/机制查重（涉及本章及邻近章的才提示，避免噪音）
        var plan = chapters.Select(c => new RhythmDetector.PlanChapter(c.Number, c.PlanEventTags,
            c.EventMechanism, string.Join(" ", new[] { c.Goal, c.Conflict, c.Summary }
                .Concat(c.MustIncludePoints ?? []).OfType<string>()))).ToList();
        foreach (var warning in RhythmDetector.Detect(plan)
                     .Where(w => w.Chapters.Any(n => Math.Abs(n - contract.ChapterNumber) <= 2)))
            context.ProductionNotes.Add($"【节奏预警·{warning.Kind}】{warning.Detail}");
        // P0-1 前章定稿供评审复用统计
        context.PriorFinals.AddRange(priorChapters
            .Where(c => !string.IsNullOrWhiteSpace(c.FinalText))
            .Select(c => (c.Number, c.FinalText!)));

        if (context.Trace is { } trace)
        {
            const int diagnosticLimit = 40;
            const int diagnosticSample = diagnosticLimit + 1;
            var selectedFacts = stateTypeFacts.Select(f => (f.Id, Field: "character_states"))
                .Concat(softFacts.Select(f => (f.Id, Field: "recent_soft_states")))
                .Concat(immutableFromFacts.Select(f => (f.Id, Field: "immutable_facts")))
                .ToDictionary(item => item.Id, item => item.Field);
            var selectedThreadIds = selectedThreads.Select(t => t.Id).ToHashSet();

            foreach (var f in availableFacts.Where(f => selectedFacts.ContainsKey(f.Id)))
                trace.Materials.Add(new(f.Id, f.FactType, f.FactKey, "已选入上下文", selectedFacts[f.Id]));
            foreach (var t in selectedThreads)
                trace.Materials.Add(new(t.Id, "PlotThread", t.Title, "已选入上下文", "active_plot_threads"));

            var excludedFacts = availableFacts.Where(f => !selectedFacts.ContainsKey(f.Id))
                .Take(diagnosticSample)
                .Select(f => new ChapterDraftMaterialTrace(f.Id, f.FactType, f.FactKey,
                    SourceExclusion(f) ?? FactSelectionExclusion(f), null))
                .ToList();
            var excludedThreads = threads.Where(t => !selectedThreadIds.Contains(t.Id))
                .Take(diagnosticSample)
                .Select(t => new ChapterDraftMaterialTrace(t.Id, "PlotThread", t.Title,
                    PlantedLater(t) ? "埋设章在当前章之后" : "超出本章伏笔数量上限", null))
                .ToList();

            try
            {
                if (excludedFacts.Count < diagnosticSample)
                {
                    var factIds = availableFacts.Select(f => f.Id).ToHashSet();
                    var outsideScope = await _factRepo.GetDraftScopeExclusionsAsync(contract.ProjectId, contract.OutlineId,
                        diagnosticSample - excludedFacts.Count, ct);
                    excludedFacts.AddRange(outsideScope.Where(f => !factIds.Contains(f.Id))
                        .Select(f => new ChapterDraftMaterialTrace(f.Id, f.FactType, f.FactKey,
                            f.OtherOutline ? "属于其他大纲" : "事实已失效", null)));
                }

                if (excludedThreads.Count < diagnosticSample)
                {
                    var threadIds = threads.Select(t => t.Id).ToHashSet();
                    var outsideScope = await _plotThreadRepo.GetDraftScopeExclusionsAsync(contract.ProjectId,
                        contract.OutlineId, outline?.ChainId, diagnosticSample - excludedThreads.Count, ct);
                    excludedThreads.AddRange(outsideScope.Where(t => !threadIds.Contains(t.Id))
                        .Select(t => new ChapterDraftMaterialTrace(
                            t.Id, "PlotThread", t.Title, PlotScopeExclusion(t, outline?.ChainId), null)));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                trace.MaterialNotes.Add("未能完整读取范围之外的资料，已保留本次实际选取结果。");
                _logger.LogWarning(ex, "Could not load excluded draft material for {ChapterId}", contract.ChapterId);
            }

            trace.Materials.AddRange(excludedFacts.Take(diagnosticLimit));
            trace.Materials.AddRange(excludedThreads.Take(diagnosticLimit));
            if (excludedFacts.Count > diagnosticLimit || excludedThreads.Count > diagnosticLimit)
                trace.MaterialNotes.Add($"未采用的 Canon 与伏笔各显示前 {diagnosticLimit} 条。");
        }

        _logger.LogDebug("事实层注入: states={States}, soft={Soft}, immutable={Immut}, threads={Threads}",
            stateTypeFacts.Count, softFacts.Count,
            immutableFromFacts.Count + immutableFromEvents.Count, threads.Count);
        return true;

        bool PlantedLater(PlotThread thread) => thread.PlantedInChapterId is Guid plantedId
            && chapterById.TryGetValue(plantedId, out var planted) && planted.Number > contract.ChapterNumber;

        string? SourceExclusion(CanonFact fact)
        {
            if (fact.SourceChapterId is not Guid sourceId) return null;
            if (!chapterById.TryGetValue(sourceId, out var source)) return "来源章不在当前大纲";
            if (source.Number >= contract.ChapterNumber) return "来源章尚未进入前文";
            return !fact.IsLocked && !ChapterStoryText.Matches(source, fact.SourceTextHash)
                ? "来源正文版本已变化" : null;
        }

        string FactSelectionExclusion(CanonFact fact)
        {
            if (fact.FactType == "UniqueEvent")
                return fact.IsLocked ? "超出不可变事实数量上限" : "未锁定的事件不进入不可变事实";
            if (fact.FactType is not ("Relationship" or "Identity" or "LifeStatus" or "WorldState"))
                return "事实类型不在本次写作支持范围";
            if (fact.IsLocked) return "状态事实按键去重或超出数量上限";
            if (lockedKeys.Contains(fact.FactKey)) return "已选入同键的锁定事实";
            return fact.SourceChapterId is Guid sourceId && recentNums.Contains(chapterById[sourceId].Number)
                ? "超出近期软状态数量上限" : "没有最近三章的来源证据";
        }
    }

    private static string PlotScopeExclusion(DraftExcludedPlotThread thread, Guid? chainId)
    {
        if (thread.Status is ForeshadowingStatus.PaidOff or ForeshadowingStatus.Abandoned)
            return "伏笔已回收或废弃";
        return thread.Visibility switch
        {
            PlotThreadVisibility.Chain => chainId is null ? "当前大纲未关联故事链" : "伏笔所属故事链与当前大纲不符",
            PlotThreadVisibility.ThisOutline => "伏笔仅对其所属大纲可见",
            _ => "本次可见伏笔查询未返回",
        };
    }
}
