using System.Text.Json;
using Mapster;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Contracts.Suggestions;
using MuseSpace.Domain.Enums;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
namespace MuseSpace.Application.Services.Story;

public sealed class ChapterAppService
{
    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);
    private readonly IChapterRepository _repository;
    private readonly IStoryOutlineRepository _outlineRepository;
    private readonly ICharacterRepository _characterRepository;
    private readonly IAgentSuggestionRepository? _suggestionRepository;

    public ChapterAppService(IChapterRepository repository, IStoryOutlineRepository outlineRepository,
        ICharacterRepository characterRepository, IAgentSuggestionRepository? suggestionRepository = null)
    {
        _repository = repository;
        _outlineRepository = outlineRepository;
        _characterRepository = characterRepository;
        _suggestionRepository = suggestionRepository;
    }

    public async Task<ChapterResponse> CreateAsync(Guid projectId, CreateChapterRequest request, CancellationToken cancellationToken = default)
    {
        var chapter = request.Adapt<Chapter>();
        chapter.Id = Guid.NewGuid();
        chapter.StoryProjectId = projectId;
        var outline = request.StoryOutlineId.HasValue
            ? await _outlineRepository.GetByIdAsync(projectId, request.StoryOutlineId.Value, cancellationToken)
            : await _outlineRepository.GetOrCreateDefaultAsync(projectId, cancellationToken);
        chapter.StoryOutlineId = outline?.Id
            ?? throw new InvalidOperationException("故事大纲不存在");
        if (request.AllowedRevealLevel.HasValue)
            chapter.AllowedRevealLevel = (ChapterRevealLevel)request.AllowedRevealLevel.Value;
        // Mapster 可能把可空集合映射为 null，需确保非空
        // round3: 目标字数区间落库默认值，低于下限触发续写修复；作者可在章计划改
        chapter.TargetWordCountMin ??= 2000;
        chapter.TargetWordCountMax ??= 3000;
        chapter.KeyCharacterIds ??= new List<Guid>();
        chapter.MustIncludePoints ??= new List<string>();
        await _repository.SaveAsync(projectId, chapter, cancellationToken);
        return await ToDetailResponseAsync(chapter, cancellationToken);
    }

    public async Task<List<ChapterResponse>> GetByProjectAsync(
        Guid projectId,
        Guid? storyOutlineId = null,
        CancellationToken cancellationToken = default)
    {
        var chapters = storyOutlineId.HasValue
            ? await _repository.GetByOutlineAsync(projectId, storyOutlineId.Value, cancellationToken)
            : await _repository.GetByProjectAsync(projectId, cancellationToken);
        return chapters.OrderBy(c => c.Number).Select(ToChapterResponse).ToList();
    }

    public async Task<ChapterResponse?> GetByIdAsync(Guid projectId, Guid chapterId, CancellationToken cancellationToken = default)
    {
        var chapter = await _repository.GetByIdAsync(projectId, chapterId, cancellationToken);
        return chapter is null ? null : await ToDetailResponseAsync(chapter, cancellationToken);
    }

    /// <summary>按项目查找章节引用的角色名称，包括历史计划引用的其他大纲角色。</summary>
    private async Task<ChapterResponse> ToDetailResponseAsync(Chapter chapter, CancellationToken cancellationToken)
    {
        var response = ToChapterResponse(chapter);
        if (chapter.KeyCharacterIds is { Count: > 0 } ids)
            response.KeyCharacterNames = await _characterRepository.GetNamesByIdsAsync(chapter.StoryProjectId, ids, cancellationToken);
        if (ReadContinuationSource(chapter) is { } source)
        {
            var previous = await _repository.GetSnapshotAsync(chapter.StoryProjectId, source.ChapterId, cancellationToken);
            var changed = previous is null || previous.StoryOutlineId != source.OutlineId || previous.Number != source.Number
                || !ChapterStoryText.Matches(previous, source.TextHash);
            response.DraftContinuation = new(source.ChapterId, source.Number, source.Title, source.IsFinal, changed);
        }
        return response;
    }

    private static ChapterContinuationSource? ReadContinuationSource(Chapter chapter)
    {
        if (string.IsNullOrWhiteSpace(chapter.ContractSnapshot) || string.IsNullOrWhiteSpace(chapter.DraftText))
            return null;

        try
        {
            return JsonSerializer.Deserialize<ChapterContract>(chapter.ContractSnapshot, SnapshotJson)?.ContinuationSource;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ChapterResponse ToChapterResponse(Chapter chapter)
    {
        var response = chapter.Adapt<ChapterResponse>();
        response.AdoptionVersion = chapter.Version;
        response.IdentityPolicy = ChapterIdentityPolicy.Read(chapter.IdentityPolicyJson);
        response.IdentityPolicyStale = chapter.IdentityPolicyStale;
        response.IdentityPolicySha256 = response.IdentityPolicy is null ? null : ChapterIdentityPolicy.SHA(chapter.IdentityPolicyJson!);
        response.DraftTextHash = chapter.DraftText is { Length: > 0 } text ? ChapterStoryText.Fingerprint(text) : null;
        if (chapter.Status is ChapterStatus.AwaitingReview or ChapterStatus.PartiallyProcessed
            && !string.IsNullOrWhiteSpace(chapter.FinalText))
            response.Status = (int)ChapterStatus.Finalized;
        return response;
    }

    public async Task<bool> DeleteAsync(Guid projectId, Guid chapterId, CancellationToken cancellationToken = default)
    {
        var existing = await _repository.GetByIdAsync(projectId, chapterId, cancellationToken);
        if (existing is null) return false;
        await _repository.DeleteAsync(projectId, chapterId, cancellationToken);
        return true;
    }

    /// <summary>批量删除章节（含关联 Scene / 草稿 / 定稿）。返回实际删除数量。</summary>
    public async Task<int> BatchDeleteAsync(Guid projectId, IEnumerable<Guid> chapterIds, CancellationToken cancellationToken = default)
        => await _repository.BatchDeleteAsync(projectId, chapterIds, cancellationToken);

    /// <summary>
    /// 批量重排章节 Number。<paramref name="orderedChapterIds"/> 顺序决定目标编号（首项 → <paramref name="startNumber"/>）。
    /// 用于消除"删除章节后编号空洞"。返回实际更新数量。
    /// </summary>
    public async Task<int> BatchReorderAsync(
        Guid projectId,
        IReadOnlyList<Guid> orderedChapterIds,
        int startNumber = 1,
        CancellationToken cancellationToken = default)
        => await _repository.BatchReorderAsync(projectId, orderedChapterIds, startNumber, cancellationToken);

    public async Task<int> BatchReorderAsync(
        Guid projectId,
        Guid storyOutlineId,
        IReadOnlyList<Guid> orderedChapterIds,
        int startNumber = 1,
        CancellationToken cancellationToken = default)
    {
        var outline = await _outlineRepository.GetByIdAsync(projectId, storyOutlineId, cancellationToken);
        if (outline is null) throw new InvalidOperationException("故事大纲不存在");
        return await _repository.BatchReorderAsync(
            projectId, storyOutlineId, orderedChapterIds, startNumber, cancellationToken);
    }

    public async Task<ChapterResponse?> UpdateAsync(Guid projectId, Guid chapterId, UpdateChapterRequest request, CancellationToken cancellationToken = default)
    {
        var existing = await _repository.GetByIdAsync(projectId, chapterId, cancellationToken);
        if (existing is null) return null;

        if ((request.Title is not null && request.Title != existing.Title) || (request.Goal is not null && request.Goal != existing.Goal) || (request.Summary is not null && request.Summary != existing.Summary))
            existing.IdentityPolicyStale=existing.IdentityPolicyJson is not null || existing.IdentityPolicyStale;
        if (request.Title is not null) existing.Title = request.Title;
        if (request.Summary is not null) existing.Summary = request.Summary;
        if (request.Goal is not null) existing.Goal = request.Goal;
        if (request.DraftText is not null && request.DraftText != existing.DraftText)
        {
            existing.DraftText = request.DraftText;
            existing.DraftSummary = null;
            existing.ContractSnapshot = null;
            existing.LastDraftTaskId = null;
        }
        var manualFinalChanged = request.FinalText is not null
            && !string.IsNullOrWhiteSpace(request.FinalText)
            && request.FinalText != existing.FinalText;
        if (request.FinalText is not null) existing.FinalText = request.FinalText;
        if (request.Status.HasValue) existing.Status = (MuseSpace.Domain.Enums.ChapterStatus)request.Status.Value;
        if (request.AllowedRevealLevel.HasValue)
            existing.AllowedRevealLevel = (ChapterRevealLevel)request.AllowedRevealLevel.Value;
        if (request.Conflict is not null) existing.Conflict = request.Conflict;
        if (request.EmotionCurve is not null) existing.EmotionCurve = request.EmotionCurve;
        if (request.KeyCharacterIds is not null) existing.KeyCharacterIds = request.KeyCharacterIds;
        if (request.MustIncludePoints is not null) existing.MustIncludePoints = request.MustIncludePoints;
        if (request.PlanEventTags is not null) existing.PlanEventTags = request.PlanEventTags;
        if (request.EventMechanism is not null) existing.EventMechanism = request.EventMechanism;
        if (request.TargetWordCountMin.HasValue) existing.TargetWordCountMin = request.TargetWordCountMin;
        if (request.TargetWordCountMax.HasValue) existing.TargetWordCountMax = request.TargetWordCountMax;
        // round4 字数区间落库校验：正数且下限不大于上限，无效区间拒绝保存而非静默落库
        if (existing.TargetWordCountMin is < 1 || existing.TargetWordCountMax is < 1
            || (existing.TargetWordCountMin is { } wMin && existing.TargetWordCountMax is { } wMax && wMin > wMax))
            throw new InvalidOperationException("目标字数区间无效：下限须为正数且不大于上限");

        await _repository.SaveAsync(projectId, existing, cancellationToken);
        if (manualFinalChanged) await QueueManualFinalExtractionAsync(projectId, existing, cancellationToken);
        return await ToDetailResponseAsync(existing, cancellationToken);
    }

    /// <summary>P1-3 手工定稿保存后生成待确认抽取清单（事件/Canon/伏笔候选），
    /// 作者在建议页确认才落表；同稿重复保存不重复生成。</summary>
    private async Task QueueManualFinalExtractionAsync(Guid projectId, Chapter chapter, CancellationToken ct)
    {
        if (_suggestionRepository is null || _characterRepository is null) return;
        try
        {
            var characters = await _characterRepository.GetByOutlineAsync(chapter.StoryOutlineId, ct);
            var extraction = ManualFinalExtractor.Extract(chapter.FinalText!, characters);
            if (extraction.Events.Count == 0 && extraction.Facts.Count == 0 && extraction.Threads.Count == 0)
                return;
            var hash = ChapterStoryText.Fingerprint(chapter.FinalText!);
            var pending = await _suggestionRepository.GetByProjectAsync(projectId,
                SuggestionCategories.ManualFinalExtraction, SuggestionStatus.Pending, null, ct);
            if (pending.Any(p => p.SourceChapterId == chapter.Id && p.SourceTextHash == hash)) return;
            var payload = new
            {
                chapterId = chapter.Id,
                outlineId = chapter.StoryOutlineId,
                chapterNumber = chapter.Number,
                events = extraction.Events.Select(e => new
                    { eventType = e.EventType, eventText = e.EventText, isIrreversible = e.IsIrreversible }),
                facts = extraction.Facts.Select(f => new
                    { factType = f.FactType, factKey = f.FactKey, factValue = f.FactValue, notes = f.Notes }),
                threads = extraction.Threads.Select(t => new { title = t.Title, description = t.Description }),
            };
            await _suggestionRepository.AddAsync(new AgentSuggestion
            {
                AgentRunId = Guid.Empty,
                StoryProjectId = projectId,
                Category = SuggestionCategories.ManualFinalExtraction,
                Title = $"第{chapter.Number}章手工定稿抽取待确认（事件{extraction.Events.Count}/事实{extraction.Facts.Count}/伏笔{extraction.Threads.Count}）",
                ContentJson = JsonSerializer.Serialize(payload, SnapshotJson),
                SourceChapterId = chapter.Id,
                SourceTextHash = hash,
            }, ct);
        }
        catch
        {
            // 抽取失败不阻断定稿保存；作者仍可手工录入资料
        }
    }

    /// <summary>
    /// 一键将 DraftText 采用为 FinalText：
    /// - 草稿为空 → 返回 (null, DraftEmpty)。
    /// - 定稿已有内容且未指定覆盖 → 返回 (null, ExistingFinalConflict)，前端弹二次确认。
    /// - 否则写入 FinalText，状态升至 Finalized（若未到此级），保留 DraftText 用于对照。
    /// </summary>
    public async Task<List<ChapterFinalVersionResponse>> ListFinalVersionsAsync(
        Guid projectId, Guid chapterId, CancellationToken cancellationToken = default) =>
        (await _repository.ListFinalVersionsAsync(projectId, chapterId, cancellationToken))
            .Select(v => new ChapterFinalVersionResponse(v.Id, v.FinalText, v.ArchivedAt)).ToList();

    public async Task<(AdoptDraftResponse? Response, string? FailureReason)> AdoptDraftAsync(
        Guid projectId,
        Guid chapterId,
        bool overrideExisting,
        CancellationToken cancellationToken = default)
    {
        var existing = await _repository.GetByIdAsync(projectId, chapterId, cancellationToken);
        if (existing is null) return (null, null);

        var draftLength = existing.DraftText?.Length ?? 0;
        var previousFinalLength = existing.FinalText?.Length ?? 0;

        if (string.IsNullOrWhiteSpace(existing.DraftText))
        {
            return (null, AdoptDraftFailureReasons.DraftEmpty);
        }

        if (previousFinalLength > 0 && !overrideExisting)
        {
            return (
                new AdoptDraftResponse
                {
                    Adopted = false,
                    DraftLength = draftLength,
                    PreviousFinalLength = previousFinalLength,
                    FinalLength = previousFinalLength,
                },
                AdoptDraftFailureReasons.ExistingFinalConflict);
        }

        if (previousFinalLength > 0 && existing.FinalText != existing.DraftText)
            await _repository.ArchiveFinalVersionAsync(projectId, chapterId, existing.FinalText!, cancellationToken);
        existing.FinalText = existing.DraftText;
        existing.Status = ChapterStatus.Finalized;

        await _repository.SaveAsync(projectId, existing, cancellationToken);

        return (
            new AdoptDraftResponse
            {
                Adopted = true,
                DraftLength = draftLength,
                PreviousFinalLength = previousFinalLength,
                FinalLength = existing.FinalText?.Length ?? 0,
                Status = (int)existing.Status,
            },
            null);
    }
}
