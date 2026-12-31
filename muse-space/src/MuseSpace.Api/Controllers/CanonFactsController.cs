using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using MuseSpace.Api.Authorization;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Services.Story;
using MuseSpace.Contracts.CanonFacts;
using MuseSpace.Contracts.Common;
using MuseSpace.Contracts.Suggestions;
using MuseSpace.Domain.Entities;

namespace MuseSpace.Api.Controllers;

/// <summary>
/// Module D 正典事实层：固定事实（Canon Fact）CRUD。
/// </summary>
[ApiController]
[ProjectAccess]
[Route("api/projects/{projectId:guid}/canon-facts")]
public class CanonFactsController : ControllerBase
{
    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);
    private readonly ICanonFactRepository _repo;
    private readonly IChapterRepository _chapters;
    private readonly ICharacterRepository _characters;
    private readonly IAgentSuggestionRepository _suggestions;

    public CanonFactsController(
        ICanonFactRepository repo,
        IChapterRepository chapters,
        ICharacterRepository characters,
        IAgentSuggestionRepository suggestions)
    {
        _repo = repo;
        _chapters = chapters;
        _characters = characters;
        _suggestions = suggestions;
    }

    /// <summary>查询项目事实，支持 ?onlyActive=true 或 ?onlyLocked=true。</summary>
    [HttpGet]
    public async Task<ActionResult<ApiResponse<List<CanonFactResponse>>>> GetAll(
        Guid projectId,
        [FromQuery] Guid? storyOutlineId,
        [FromQuery] bool onlyActive = false,
        [FromQuery] bool onlyLocked = false,
        CancellationToken ct = default)
    {
        var list = storyOutlineId.HasValue
            ? onlyLocked
                ? await _repo.GetLockedByOutlineAsync(projectId, storyOutlineId.Value, ct)
                : onlyActive
                    ? await _repo.GetActiveByOutlineAsync(projectId, storyOutlineId.Value, ct)
                    : await _repo.GetByOutlineAsync(projectId, storyOutlineId.Value, ct)
            : onlyLocked
                ? await _repo.GetLockedAsync(projectId, ct)
                : onlyActive
                    ? await _repo.GetActiveAsync(projectId, ct)
                    : await _repo.GetByProjectAsync(projectId, ct);
        return Ok(ApiResponse<List<CanonFactResponse>>.Ok(list.Select(ToResp).ToList()));
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<ApiResponse<CanonFactResponse>>> GetOne(
        Guid projectId, Guid id, CancellationToken ct)
    {
        var item = await _repo.GetByIdAsync(projectId, id, ct);
        return item is null
            ? NotFound(ApiResponse<CanonFactResponse>.Fail("事实不存在"))
            : Ok(ApiResponse<CanonFactResponse>.Ok(ToResp(item)));
    }

    [HttpPost]
    public async Task<ActionResult<ApiResponse<CanonFactResponse>>> Create(
        Guid projectId, [FromBody] UpsertCanonFactRequest req, CancellationToken ct)
    {
        var fact = new CanonFact
        {
            StoryProjectId = projectId,
            StoryOutlineId = req.StoryOutlineId ?? Guid.Empty,
            FactType = req.FactType,
            SubjectId = req.SubjectId,
            ObjectId = req.ObjectId,
            FactKey = req.FactKey,
            FactValue = req.FactValue,
            SourceChapterId = req.SourceChapterId,
            Confidence = req.Confidence ?? 1.0,
            IsLocked = req.IsLocked ?? false,
            WriterVisible = req.WriterVisible ?? false,
            InvalidatedByChapterId = req.InvalidatedByChapterId,
            Notes = req.Notes,
        };
        var saved = await _repo.AddAsync(fact, ct);
        return Ok(ApiResponse<CanonFactResponse>.Ok(ToResp(saved)));
    }

    [HttpPut("{id:guid}")]
    public async Task<ActionResult<ApiResponse<CanonFactResponse>>> Update(
        Guid projectId, Guid id, [FromBody] UpsertCanonFactRequest req, CancellationToken ct)
    {
        var item = await _repo.GetByIdAsync(projectId, id, ct);
        if (item is null) return NotFound(ApiResponse<CanonFactResponse>.Fail("事实不存在"));

        item.FactType = req.FactType;
        if (req.StoryOutlineId.HasValue)
            item.StoryOutlineId = req.StoryOutlineId.Value;
        item.SubjectId = req.SubjectId;
        item.ObjectId = req.ObjectId;
        item.FactKey = req.FactKey;
        item.FactValue = req.FactValue;
        item.SourceChapterId = req.SourceChapterId;
        item.Confidence = req.Confidence ?? item.Confidence;
        item.IsLocked = req.IsLocked ?? item.IsLocked;
        item.WriterVisible = req.WriterVisible ?? item.WriterVisible;
        item.InvalidatedByChapterId = req.InvalidatedByChapterId;
        item.Notes = req.Notes;

        await _repo.UpdateAsync(item, ct);
        return Ok(ApiResponse<CanonFactResponse>.Ok(ToResp(item)));
    }

    /// <summary>锁定 / 解锁 / 修正文案。</summary>
    [HttpPatch("{id:guid}")]
    public async Task<ActionResult<ApiResponse<CanonFactResponse>>> Patch(
        Guid projectId, Guid id, [FromBody] PatchCanonFactRequest req, CancellationToken ct)
    {
        var item = await _repo.GetByIdAsync(projectId, id, ct);
        if (item is null) return NotFound(ApiResponse<CanonFactResponse>.Fail("事实不存在"));

        if (req.FactValue is not null) item.FactValue = req.FactValue;
        if (req.IsLocked is not null) item.IsLocked = req.IsLocked.Value;
        if (req.WriterVisible is not null) item.WriterVisible = req.WriterVisible.Value;
        if (req.InvalidatedByChapterId is not null) item.InvalidatedByChapterId = req.InvalidatedByChapterId;
        if (req.Notes is not null) item.Notes = req.Notes;

        await _repo.UpdateAsync(item, ct);
        return Ok(ApiResponse<CanonFactResponse>.Ok(ToResp(item)));
    }

    /// <summary>
    /// 回填：遍历定稿章（有 FinalText），复用 ManualFinalExtractor 生成待确认抽取建议
    /// （与手工定稿保存时同一清单格式，作者在建议页确认后才落事件/Canon/伏笔表）。
    /// 同章同稿已有任一状态的抽取建议则跳过，重复调用幂等、不复活已驳回清单。
    /// </summary>
    [HttpPost("backfill")]
    public async Task<ActionResult<ApiResponse<BackfillCanonFactsResponse>>> Backfill(
        Guid projectId, [FromBody] BackfillCanonFactsRequest? req, CancellationToken ct)
    {
        var all = req?.StoryOutlineId is { } outlineId
            ? await _chapters.GetByOutlineAsync(projectId, outlineId, ct)
            : await _chapters.GetByProjectAsync(projectId, ct);
        var finalized = all
            .Where(c => !string.IsNullOrWhiteSpace(c.FinalText))
            .OrderBy(c => c.StoryOutlineId).ThenBy(c => c.Number)
            .ToList();

        var existing = await _suggestions.GetByProjectAsync(
            projectId, SuggestionCategories.ManualFinalExtraction, null, null, ct);
        var seen = existing
            .Where(s => s.SourceChapterId.HasValue && s.SourceTextHash is not null)
            .Select(s => (s.SourceChapterId!.Value, s.SourceTextHash!))
            .ToHashSet();

        var charactersByOutline = new Dictionary<Guid, List<Character>>();
        var result = new BackfillCanonFactsResponse { ScannedChapters = finalized.Count };
        foreach (var chapter in finalized)
        {
            var hash = ChapterStoryText.Fingerprint(chapter.FinalText!);
            if (seen.Contains((chapter.Id, hash)))
            {
                result.SkippedChapters++;
                continue;
            }
            if (!charactersByOutline.TryGetValue(chapter.StoryOutlineId, out var characters))
            {
                characters = await _characters.GetByOutlineAsync(chapter.StoryOutlineId, ct);
                charactersByOutline[chapter.StoryOutlineId] = characters;
            }
            var extraction = ManualFinalExtractor.Extract(chapter.FinalText!, characters);
            if (extraction.Events.Count == 0 && extraction.Facts.Count == 0 && extraction.Threads.Count == 0)
            {
                result.SkippedChapters++;
                continue;
            }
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
            await _suggestions.AddAsync(new AgentSuggestion
            {
                AgentRunId = Guid.Empty,
                StoryProjectId = projectId,
                Category = SuggestionCategories.ManualFinalExtraction,
                Title = $"第{chapter.Number}章定稿抽取待确认（回填：事件{extraction.Events.Count}/事实{extraction.Facts.Count}/伏笔{extraction.Threads.Count}）",
                ContentJson = JsonSerializer.Serialize(payload, PayloadJson),
                SourceChapterId = chapter.Id,
                SourceTextHash = hash,
            }, ct);
            seen.Add((chapter.Id, hash));
            result.CreatedSuggestions++;
            result.EventCandidates += extraction.Events.Count;
            result.FactCandidates += extraction.Facts.Count;
            result.ThreadCandidates += extraction.Threads.Count;
        }

        result.Message = result.CreatedSuggestions > 0
            ? $"已扫描 {result.ScannedChapters} 章定稿，生成 {result.CreatedSuggestions} 份待确认抽取清单（事件{result.EventCandidates}/事实{result.FactCandidates}/伏笔{result.ThreadCandidates}），请到建议页确认后落表。"
            : result.ScannedChapters == 0
                ? "暂无定稿章可回填，请先完成章节定稿。"
                : $"已扫描 {result.ScannedChapters} 章定稿，未生成新清单（同稿已抽取或无可抽取候选）。";
        return Ok(ApiResponse<BackfillCanonFactsResponse>.Ok(result));
    }

    [HttpDelete("{id:guid}")]
    public async Task<ActionResult<ApiResponse<object>>> Delete(
        Guid projectId, Guid id, CancellationToken ct)
    {
        await _repo.DeleteAsync(projectId, id, ct);
        return Ok(ApiResponse<object>.Ok(new { }));
    }

    private static CanonFactResponse ToResp(CanonFact f) => new()
    {
        Id = f.Id,
        StoryProjectId = f.StoryProjectId,
        StoryOutlineId = f.StoryOutlineId,
        FactType = f.FactType,
        SubjectId = f.SubjectId,
        ObjectId = f.ObjectId,
        FactKey = f.FactKey,
        FactValue = f.FactValue,
        SourceChapterId = f.SourceChapterId,
        Confidence = f.Confidence,
        IsLocked = f.IsLocked,
        WriterVisible = f.WriterVisible,
        InvalidatedByChapterId = f.InvalidatedByChapterId,
        Notes = f.Notes,
        CreatedAt = f.CreatedAt,
        UpdatedAt = f.UpdatedAt,
    };
}
