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
        var recentChapters = chapters
            .Where(c => c.Number < contract.ChapterNumber)
            .OrderByDescending(c => c.Number)
            .Take(3)
            .OrderBy(c => c.Number)
            .ToList();

        // Irreversible events are provided by FactContext to avoid sending them twice.
        var eventLines = new List<string>();
        foreach (var chapter in recentChapters)
        {
            var events = await _eventRepo.GetByChapterAsync(contract.ProjectId, chapter.Id, ct);
            eventLines.AddRange(events
                .Where(e => !e.IsIrreversible && (e.AuthorManaged == true || ChapterStoryText.Matches(chapter, e.SourceTextHash)))
                .Select(e => $"第 {chapter.Number} 章 · [{e.EventType}] {e.EventText}"));
        }

        context.PromptVariables["timeline_events"] = string.Join("\n", eventLines);
        _logger.LogDebug("事件线注入: {Count} 条", eventLines.Count);
        return true;
    }
}
