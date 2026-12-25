using System.Text.Json;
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
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Persistence;
using MuseSpace.Infrastructure.Llm;

namespace MuseSpace.Infrastructure.Jobs;

/// <summary>
/// Module D 正典事实层 / 固定事实抽取 Job。
/// 由 ChapterDraftJob 草稿落库后异步触发；与 ChapterEventExtractionJob 并行。
/// 把本章里 **状态变化** 写入 canon_facts，新建项目级事实账本。
/// </summary>
public sealed class CanonFactExtractionJob
{
    private const string TaskType = "canon-fact-extract";

    private readonly IAgentRunner _agentRunner;
    private readonly IChapterRepository _chapterRepo;
    private readonly ICanonFactRepository _factRepo;
    private readonly ICharacterRepository _characterRepo;
    private readonly AgentSuggestionAppService _suggestionService;
    private readonly IAgentProgressNotifier _progressNotifier;
    private readonly LlmProviderSelector _selector;
    private readonly MuseSpaceDbContext _db;
    private readonly IFeatureFlagService _featureFlags;
    private readonly IBackgroundJobClient _backgroundJobs;
    private readonly ILogger<CanonFactExtractionJob> _logger;

    public CanonFactExtractionJob(
        IAgentRunner agentRunner,
        IChapterRepository chapterRepo,
        ICanonFactRepository factRepo,
        ICharacterRepository characterRepo,
        AgentSuggestionAppService suggestionService,
        IAgentProgressNotifier progressNotifier,
        LlmProviderSelector selector,
        MuseSpaceDbContext db,
        IFeatureFlagService featureFlags,
        IBackgroundJobClient backgroundJobs,
        ILogger<CanonFactExtractionJob> logger)
    {
        _agentRunner = agentRunner;
        _chapterRepo = chapterRepo;
        _factRepo = factRepo;
        _characterRepo = characterRepo;
        _suggestionService = suggestionService;
        _progressNotifier = progressNotifier;
        _selector = selector;
        _db = db;
        _featureFlags = featureFlags;
        _backgroundJobs = backgroundJobs;
        _logger = logger;
    }

    public Task<bool> ExecuteAsync(Guid projectId, Guid chapterId, Guid? userId)
        => RunForDraftAsync(null, projectId, chapterId, userId);

    internal async Task<bool> RunForDraftAsync(DraftOrigin? origin, Guid projectId, Guid chapterId, Guid? userId)
    {
        if (!await _featureFlags.IsEnabledAsync(FeatureFlagKeys.AutoCanonFactExtraction, defaultValue: true))
        {
            _logger.LogInformation("[CanonFactExtract] Skipped by feature flag for project {ProjectId}", projectId);
            return true;
        }
        await ApplyUserLlmPreferenceAsync(userId);
        await _progressNotifier.NotifyStartedAsync(projectId, TaskType);

        try
        {
            var chapter = await _chapterRepo.GetByIdAsync(projectId, chapterId);
            var text = chapter is null ? null : ChapterStoryText.GetCurrent(chapter);
            if (chapter is null || string.IsNullOrWhiteSpace(text))
            {
                await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "章节不存在或暂无正文");
                return false;
            }
            if (origin is not null && !origin.Matches(chapter, true)) return false;
            var sourceTextHash = ChapterStoryText.Fingerprint(text);

            var characters = NativeFirstCaseApproval.IsConfigured ? [] : await _characterRepo.GetByProjectAsync(projectId);
            var charsText = characters.Count == 0
                ? "（暂无角色）"
                : string.Join("\n", characters.Select(c => $"- {c.Id} | {c.Name}"));

            var formalRows = NativeFirstCaseApproval.IsConfigured
                ? await NativeFirstCaseApproval.SelectedRowsAsync<CanonFact>(_db,"facts",x=>x.Id) : null;
            var formalIds=formalRows?.Select(x=>x.Id).ToHashSet();
            if(formalRows is not null)
            {
                var live=await _db.CanonFacts.AsNoTracking().Where(x=>formalIds!.Contains(x.Id)).ToListAsync();
                if(live.Count!=formalRows.Count || formalRows.Any(p=>!live.Any(x=>x.Id==p.Id && x.StoryProjectId==p.StoryProjectId &&
                    x.StoryOutlineId==p.StoryOutlineId && x.FactType==p.FactType && x.FactKey==p.FactKey && x.FactValue==p.FactValue &&
                    x.SourceChapterId==p.SourceChapterId && x.SourceTextHash==p.SourceTextHash && x.IsLocked==p.IsLocked &&
                    x.InvalidatedByChapterId==p.InvalidatedByChapterId && x.SubjectId==p.SubjectId && x.ObjectId==p.ObjectId)))
                    throw new LocalDotHoldException();
            }
            var chapters = (await _chapterRepo.GetByOutlineAsync(projectId, chapter.StoryOutlineId))
                .ToDictionary(item => item.Id);
            var existingFacts = (formalIds is null ? await _factRepo.GetActiveByOutlineAsync(projectId, chapter.StoryOutlineId)
                : formalRows!)
                .Where(fact => !fact.SourceChapterId.HasValue
                    || (chapters.TryGetValue(fact.SourceChapterId.Value, out var source)
                        && source.Number <= chapter.Number
                        && (fact.IsLocked || ChapterStoryText.Matches(source, fact.SourceTextHash))))
                .ToList();
            var factsText = existingFacts.Count == 0
                ? "（暂无）"
                : string.Join("\n", existingFacts.Select(f =>
                    $"- {f.FactKey} = {f.FactValue} ({f.FactType}, locked={f.IsLocked})"));

            var prompt = $$"""
                ## 项目角色清单（id | 名字）

                {{charsText}}

                ## 当前已记录的活跃事实

                {{factsText}}

                ## 待分析章节正文（第 {{chapter.Number}} 章 {{chapter.Title}}）

                {{text}}
                """;

            await _progressNotifier.NotifyGeneratingAsync(projectId, TaskType);

            var ctx = new AgentRunContext { UserId = userId, ProjectId = projectId };
            LocalDotPhases.PinStructuralAgentContext(ctx, origin);
            var result = await _agentRunner.RunAsync(
                CanonFactExtractionAgentDefinition.AgentName, prompt, ctx);

            if (!result.Success)
            {
                await _progressNotifier.NotifyFailedAsync(projectId, TaskType,
                    result.ErrorMessage ?? "Agent 执行失败");
                return false;
            }

            var output = Internal.LlmJsonExtractor.TryDeserialize<ExtractionOutput>(result.Output);
            if (output is null)
            {
                _logger.LogWarning("[CanonFactExtract] Failed to parse output for chapter {ChapterId}", chapterId);
                await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "无法解析 AI 输出");
                return false;
            }

            if (origin is not null && await StagedDerivedPublication.RequiresStagingAsync(_db, origin))
            {
                if (output.NewFacts is null || output.Invalidations is null || output.Invalidations.Count != 0) return false;
                if (output.NewFacts.Any(f => string.IsNullOrWhiteSpace(f.FactType) ||
                    string.IsNullOrWhiteSpace(f.FactKey) || string.IsNullOrWhiteSpace(f.FactValue))) return false;
                // Rediscovering an identical established fact is a no-op; a conflicting assertion is not auto-published.
                var candidates = new List<CanonFact>();
                foreach (var f in output.NewFacts)
                {
                    var existing = await _factRepo.GetByKeyAsync(projectId, chapter.StoryOutlineId, f.FactType!, f.FactKey!);
                    if (existing is not null)
                    {
                        if (formalIds is not null && !formalIds.Contains(existing.Id) || existing.InvalidatedByChapterId.HasValue || existing.FactValue != f.FactValue) return false;
                        continue;
                    }
                    candidates.Add(new CanonFact
                    {
                        StoryProjectId = projectId, StoryOutlineId = chapter.StoryOutlineId,
                        FactType = f.FactType!, FactKey = f.FactKey!, FactValue = f.FactValue!,
                        SubjectId = Helpers.CharacterNameMatcher.FindBestMatch(f.SubjectName, characters.ToList()),
                        ObjectId = Helpers.CharacterNameMatcher.FindBestMatch(f.ObjectName, characters.ToList()),
                        SourceChapterId = chapterId, SourceTextHash = sourceTextHash, Notes = f.Notes,
                        Confidence = Math.Clamp(f.Confidence ?? 1.0, 0.0, 1.0),
                    });
                }
                var staged = await StagedDerivedPublication.StageAsync(_db, origin, "facts", candidates);
                if (staged) await _progressNotifier.NotifyDoneAsync(projectId, TaskType, "事实候选待采用，尚未发布");
                return staged;
            }

            await using var write = await DraftOutputWrite.BeginAsync(_db, origin, "facts",
                [], requiresStoryText: true);
            if (!write.CanApply) return write.AlreadyApplied;
            var current = await _chapterRepo.GetSnapshotAsync(projectId, chapterId);
            if (current is null || current.StoryOutlineId != chapter.StoryOutlineId || current.Number != chapter.Number
                || !ChapterStoryText.Matches(current, sourceTextHash))
            {
                await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "正文已更新，旧版本的事实未写入");
                return false;
            }

            // RE S4-5: 模糊角色名匹配
            var charList = characters.ToList();

            int created = 0, updated = 0, invalidated = 0;

            // 1. 新事实：去重写入（已存在同 key → 仅当 value 变化时更新）
            foreach (var f in output.NewFacts ?? new List<NewFactItem>())
            {
                if (string.IsNullOrWhiteSpace(f.FactType) ||
                    string.IsNullOrWhiteSpace(f.FactKey) ||
                    string.IsNullOrWhiteSpace(f.FactValue))
                    continue;

                var existing = await _factRepo.GetByKeyAsync(
                    projectId, chapter.StoryOutlineId, f.FactType!, f.FactKey!);
                if (existing is { IsLocked: true }
                    || (existing?.SourceChapterId is Guid existingSourceId
                        && chapters.TryGetValue(existingSourceId, out var existingSource)
                        && existingSource.Number > chapter.Number))
                    continue;

                if (existing is null)
                {
                    await _factRepo.AddAsync(new CanonFact
                    {
                        StoryProjectId = projectId,
                        StoryOutlineId = chapter.StoryOutlineId,
                        FactType = f.FactType!,
                        SubjectId = Helpers.CharacterNameMatcher.FindBestMatch(f.SubjectName, charList),
                        ObjectId = Helpers.CharacterNameMatcher.FindBestMatch(f.ObjectName, charList),
                        FactKey = f.FactKey!,
                        FactValue = f.FactValue!,
                        SourceChapterId = chapterId,
                        SourceTextHash = sourceTextHash,
                        Confidence = Math.Clamp(f.Confidence ?? 1.0, 0.0, 1.0),
                        Notes = f.Notes,
                    });
                    created++;
                }
                else if (!string.Equals(existing.FactValue, f.FactValue, StringComparison.Ordinal)
                    || existing.InvalidatedByChapterId.HasValue
                    || (existing.SourceChapterId == chapterId && existing.SourceTextHash != sourceTextHash))
                {
                    existing.FactValue = f.FactValue!;
                    existing.SourceChapterId = chapterId;
                    existing.SourceTextHash = sourceTextHash;
                    existing.InvalidatedByChapterId = null;
                    if (f.Confidence is not null) existing.Confidence = Math.Clamp(f.Confidence.Value, 0.0, 1.0);
                    if (!string.IsNullOrWhiteSpace(f.Notes)) existing.Notes = f.Notes;
                    await _factRepo.UpdateAsync(existing);
                    updated++;
                }
            }

            // 2. 失效：仅对存在且未锁定的事实标记，锁定项需用户手动确认
            foreach (var inv in output.Invalidations ?? new List<InvalidationItem>())
            {
                if (string.IsNullOrWhiteSpace(inv.FactKey)) continue;
                var priorFact = existingFacts.FirstOrDefault(x => x.FactKey == inv.FactKey);
                if (priorFact is null || priorFact.IsLocked) continue;
                var match = await _factRepo.GetByKeyAsync(projectId, chapter.StoryOutlineId, priorFact.FactType, priorFact.FactKey);
                if (match is null || match.IsLocked || match.UpdatedAt != priorFact.UpdatedAt) continue;
                match.InvalidatedByChapterId = chapterId;
                if (!string.IsNullOrWhiteSpace(inv.Reason)) match.Notes = inv.Reason;
                await _factRepo.UpdateAsync(match);
                invalidated++;
            }

            if (created + updated + invalidated > 0)
            {
                var contentJson = JsonSerializer.Serialize(new
                {
                    chapterId,
                    created,
                    updated,
                    invalidated,
                    newFacts = output.NewFacts,
                    invalidations = output.Invalidations,
                }, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    WriteIndented = false,
                });

                await _suggestionService.CreateAsync(
                    agentRunId: ctx.RunId,
                    storyProjectId: projectId,
                    category: SuggestionCategories.CanonFact,
                    title: $"Canon 事实：新增 {created} / 更新 {updated} / 失效 {invalidated}",
                    contentJson: contentJson,
                sourceChapterId: origin?.ChapterId, sourceDraftTaskId: origin?.TaskId, sourceTextHash: origin?.Hash);
            }

            await write.CommitAsync();
            await _progressNotifier.NotifyDoneAsync(projectId, TaskType,
                $"Canon 事实抽取完成：新增 {created}，更新 {updated}，失效 {invalidated}");
            _logger.LogInformation("[CanonFactExtract] chapter={ChapterId} created={C} updated={U} invalidated={I}",
                chapterId, created, updated, invalidated);

            // 抽取完成后进行 Canon 冲突检测
            _backgroundJobs.Enqueue<CanonConflictCheckJob>(
                j => j.ExecuteAsync(projectId, chapterId, userId));

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[CanonFactExtract] Unexpected error chapter={ChapterId}", chapterId);
            await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "Canon 事实抽取失败");
            return false;
        }
    }

    private static Guid? LookupId(string? name, IReadOnlyList<Domain.Entities.Character> chars)
        => Helpers.CharacterNameMatcher.FindBestMatch(name, chars);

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

    private sealed class ExtractionOutput
    {
        public List<NewFactItem>? NewFacts { get; set; }
        public List<InvalidationItem>? Invalidations { get; set; }
    }

    private sealed class NewFactItem
    {
        public string? FactType { get; set; }
        public string? SubjectName { get; set; }
        public string? ObjectName { get; set; }
        public string? FactKey { get; set; }
        public string? FactValue { get; set; }
        public double? Confidence { get; set; }
        public string? Notes { get; set; }
    }

    private sealed class InvalidationItem
    {
        public string? FactKey { get; set; }
        public string? Reason { get; set; }
    }
}
