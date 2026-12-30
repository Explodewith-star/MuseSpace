using System.Text.Json;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Abstractions.Suggestions;
using MuseSpace.Contracts.Suggestions;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;

namespace MuseSpace.Application.Services.Suggestions;

/// <summary>P1-3 手工定稿抽取清单的确认落表：作者接受建议后，
/// 事件/Canon/伏笔候选才写入正式表（去重：同文事件、同键事实、同名伏笔不重复建）。</summary>
public sealed class ManualFinalExtractionApplier(
    IChapterEventRepository events,
    ICanonFactRepository facts,
    IPlotThreadRepository threads) : ISuggestionApplier
{
    public string Category => SuggestionCategories.ManualFinalExtraction;

    public sealed record Payload(
        Guid ChapterId, Guid OutlineId, int ChapterNumber,
        List<EventItem> Events, List<FactItem> Facts, List<ThreadItem> Threads);
    public sealed record EventItem(string EventType, string EventText, bool IsIrreversible);
    public sealed record FactItem(string FactType, string FactKey, string FactValue, string Notes);
    public sealed record ThreadItem(string Title, string Description);

    public async Task<Guid> ApplyAsync(AgentSuggestion suggestion, CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Deserialize<Payload>(suggestion.ContentJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("抽取清单内容无法解析");
        var projectId = suggestion.StoryProjectId;

        var existingEvents = await events.GetByChapterAsync(projectId, payload.ChapterId, cancellationToken);
        var order = existingEvents.Count;
        foreach (var item in payload.Events.Where(e => existingEvents.All(x => x.EventText != e.EventText)))
        {
            await events.AddAsync(new ChapterEvent
            {
                StoryProjectId = projectId,
                StoryOutlineId = payload.OutlineId,
                ChapterId = payload.ChapterId,
                Order = order++,
                EventType = item.EventType,
                EventText = item.EventText,
                Importance = item.IsIrreversible ? "High" : "Medium",
                IsIrreversible = item.IsIrreversible,
                AuthorManaged = true,
            }, cancellationToken);
        }

        foreach (var item in payload.Facts)
        {
            var existing = await facts.GetByKeyAsync(projectId, payload.OutlineId,
                item.FactType, item.FactKey, cancellationToken);
            if (existing is not null) continue;
            await facts.AddAsync(new CanonFact
            {
                StoryProjectId = projectId,
                StoryOutlineId = payload.OutlineId,
                FactType = item.FactType,
                FactKey = item.FactKey,
                FactValue = item.FactValue,
                SourceChapterId = payload.ChapterId,
                Confidence = 1.0,
                IsLocked = false,
                Notes = item.Notes,
            }, cancellationToken);
        }

        var existingThreads = await threads.GetByProjectAsync(projectId, cancellationToken);
        foreach (var item in payload.Threads.Where(t => existingThreads.All(x => x.Title != t.Title)))
        {
            await threads.AddAsync(new PlotThread
            {
                StoryProjectId = projectId,
                Title = item.Title,
                Description = item.Description,
                Importance = "Medium",
                Status = ForeshadowingStatus.Introduced,
                PlantedInChapterId = payload.ChapterId,
                PlantedChapterNumber = payload.ChapterNumber,
                OutlineId = payload.OutlineId,
            }, cancellationToken);
        }
        return payload.ChapterId;
    }

    public Task RetractAsync(AgentSuggestion suggestion, CancellationToken cancellationToken = default)
        => Task.CompletedTask; // 已落表资料由作者在各资料页自行增删，不自动回滚
}
