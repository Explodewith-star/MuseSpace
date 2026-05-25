using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Domain.Entities;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S2-4 (Order=31): 加载近期事件线（最近3章事件 + 不可逆事件标记）。
/// </summary>
public sealed class TimelineContextStep : IDraftPipelineStep
{
    public string Name => "TimelineContext";
    public int Order => 31;

    private readonly IChapterEventRepository _eventRepo;
    private readonly IChapterRepository _chapterRepo;
    private readonly ILogger<TimelineContextStep> _logger;

    public TimelineContextStep(
        IChapterEventRepository eventRepo,
        IChapterRepository chapterRepo,
        ILogger<TimelineContextStep> logger)
    {
        _eventRepo = eventRepo;
        _chapterRepo = chapterRepo;
        _logger = logger;
    }

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        var contract = context.Contract!;
        var chapters = await _chapterRepo.GetByOutlineAsync(contract.ProjectId, contract.OutlineId, ct);
        var chapterById = chapters.ToDictionary(c => c.Id, c => c);

        // 只取编号严格小于当前章的"已发生"事件
        var priorChapterIds = chapters
            .Where(c => c.Number < contract.ChapterNumber)
            .OrderByDescending(c => c.Number)
            .ToList();

        var recentEventChapterIds = priorChapterIds
            .Take(3)
            .Select(c => c.Id)
            .ToHashSet();

        var allEvents = await _eventRepo.GetByProjectAsync(contract.ProjectId, ct);
        var eventLines = allEvents
            .Where(e => recentEventChapterIds.Contains(e.ChapterId))
            .OrderBy(e => chapterById.TryGetValue(e.ChapterId, out var ch) ? ch.Number : int.MaxValue)
            .ThenBy(e => e.Order)
            .Select(e =>
            {
                var num = chapterById.TryGetValue(e.ChapterId, out var ch) ? $"第 {ch.Number} 章" : "未知章";
                var marker = e.IsIrreversible ? "★" : "·";
                return $"{num} {marker} [{e.EventType}] {e.EventText}";
            })
            .ToList();

        context.PromptVariables["timeline_events"] = string.Join("\n", eventLines);
        _logger.LogDebug("事件线注入: {Count} 条", eventLines.Count);
        return true;
    }
}
