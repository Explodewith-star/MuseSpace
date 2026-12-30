using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Api.Authorization;
using MuseSpace.Contracts.Common;
using MuseSpace.Domain.Entities;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Controllers;

/// <summary>
/// round2 八件统一 API（2026-12-30）：①知识台账+演变+触发注入 ②因果断链 ③盲读评审+重写门槛
/// ④定稿回写+伏笔临期 ⑤脑暴启动 ⑥上下文预览+段落局部重写 ⑦版本库快照/diff/回滚。
/// 写操作均作者显式触发；回写只产待确认条目；段落重写/回滚先快照；不自动改定稿。
/// </summary>
[ApiController]
[ProjectAccess]
[Route("api/projects/{projectId:guid}/iteration2")]
public class IterationRound2Controller : ControllerBase
{
    private readonly MuseSpaceDbContext _db;
    public IterationRound2Controller(MuseSpaceDbContext db) => _db = db;

    // ── 总览 ────────────────────────────────────────────────────
    [HttpGet("overview")]
    public async Task<ActionResult<ApiResponse<object>>> Overview(Guid projectId, CancellationToken ct)
    {
        var knowledge = await _db.KnowledgeEntries.Where(k => k.StoryProjectId == projectId)
            .OrderBy(k => k.ValidFromChapter).ThenBy(k => k.CreatedAt).ToListAsync(ct);
        var chapters = await _db.Chapters.Where(c => c.StoryProjectId == projectId)
            .Select(c => new { c.Id, c.Number, HasFinal = c.FinalText != null && c.FinalText != "" })
            .ToListAsync(ct);
        var numberById = chapters.ToDictionary(c => c.Id, c => c.Number);
        var latestFinal = chapters.Where(c => c.HasFinal).Select(c => c.Number).DefaultIfEmpty(0).Max();
        var events = await _db.ChapterEvents.Where(e => e.StoryProjectId == projectId).ToListAsync(ct);
        var threads = await _db.PlotThreads.Where(t => t.StoryProjectId == projectId).ToListAsync(ct);
        var reviews = await _db.BlindReviews.Where(r => r.StoryProjectId == projectId)
            .OrderBy(r => r.ChapterNumber).ThenBy(r => r.CreatedAt).ToListAsync(ct);
        var versionCount = await _db.ChapterTextVersions.CountAsync(v => v.StoryProjectId == projectId, ct);
        return Ok(ApiResponse<object>.Ok(new
        {
            knowledge = knowledge.Select(ToKnowledge),
            evolution = IterationRound2Logic.EvolutionTimeline(knowledge)
                .Select(x => new { factKey = x.FactKey, versions = x.Versions.Select(ToKnowledge) }),
            causalityWarnings = IterationRound2Logic.CausalityWarnings(events, numberById)
                .Select(w => new { w.EventId, chapter = w.ChapterNumber, w.EventText, w.Reason, w.Level }),
            events = events.OrderBy(e => numberById.GetValueOrDefault(e.ChapterId, 0))
                .Select(e => new
                {
                    e.Id, chapter = numberById.GetValueOrDefault(e.ChapterId, 0), e.EventText,
                    e.Importance, e.IsIrreversible, e.CauseEventId, e.CauseText, e.EffectText
                }),
            eventCount = events.Count,
            foreshadowWarnings = IterationRound2Logic.ForeshadowWarnings(threads, latestFinal)
                .Select(w => new { w.ThreadId, w.Title, w.Level, w.Detail }),
            latestFinalChapter = latestFinal,
            reviews = reviews.Select(r => new
            {
                r.Id, r.ChapterId, chapter = r.ChapterNumber, r.Reviewer, r.Score,
                r.DimensionsJson, r.Issues, r.Threshold, passed = r.Score >= r.Threshold, r.CreatedAt
            }),
            versionCount
        }));
    }

    private static object ToKnowledge(KnowledgeEntry k) => new
    {
        k.Id, k.CharacterId, k.CharacterName, k.FactKey, k.Fact, k.Keywords,
        k.ValidFromChapter, k.ValidToChapter, k.SourceChapterNumber, k.Confidence,
        k.Status, k.WriterVisible, k.CreatedAt
    };

    // ── ① 知识台账 CRUD + 确认 ──────────────────────────────────
    public sealed record KnowledgeRequest(string CharacterName, string FactKey, string Fact,
        string? Keywords, int ValidFromChapter, int? ValidToChapter, bool WriterVisible = true);

    [HttpPost("knowledge")]
    public async Task<ActionResult<ApiResponse<object>>> AddKnowledge(
        Guid projectId, [FromBody] KnowledgeRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.FactKey) || string.IsNullOrWhiteSpace(req.Fact))
            return BadRequest(ApiResponse<object>.Fail("FactKey 与 Fact 必填"));
        var entry = new KnowledgeEntry
        {
            StoryProjectId = projectId, CharacterName = req.CharacterName ?? "",
            FactKey = req.FactKey.Trim(), Fact = req.Fact.Trim(), Keywords = req.Keywords,
            ValidFromChapter = Math.Max(1, req.ValidFromChapter), ValidToChapter = req.ValidToChapter,
            Status = "Confirmed", WriterVisible = req.WriterVisible, Confidence = 1.0
        };
        _db.KnowledgeEntries.Add(entry);
        await _db.SaveChangesAsync(ct);
        return Ok(ApiResponse<object>.Ok(ToKnowledge(entry)));
    }

    [HttpPost("knowledge/{id:guid}/decide")]
    public async Task<ActionResult<ApiResponse<object>>> DecideKnowledge(
        Guid projectId, Guid id, [FromBody] DecideRequest req, CancellationToken ct)
    {
        var entry = await _db.KnowledgeEntries.FirstOrDefaultAsync(
            k => k.Id == id && k.StoryProjectId == projectId, ct);
        if (entry is null) return NotFound(ApiResponse<object>.Fail("台账条目不存在"));
        entry.Status = req.Confirm ? "Confirmed" : "Rejected";
        entry.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return Ok(ApiResponse<object>.Ok(ToKnowledge(entry)));
    }
    public sealed record DecideRequest(bool Confirm);

    // ── ⑥ 上下文预览（触发注入清单，生成前可见）──────────────────
    [HttpGet("chapters/{chapterId:guid}/context-preview")]
    public async Task<ActionResult<ApiResponse<object>>> ContextPreview(
        Guid projectId, Guid chapterId, [FromQuery] string? extraText, CancellationToken ct)
    {
        var chapter = await _db.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapterId && c.StoryProjectId == projectId, ct);
        if (chapter is null) return NotFound(ApiResponse<object>.Fail("章节不存在"));
        var context = string.Join("\n", new[]
        {
            chapter.Title, chapter.Goal, chapter.Conflict, chapter.Summary,
            string.Join(" ", chapter.MustIncludePoints), extraText
        }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var entries = await _db.KnowledgeEntries.Where(k => k.StoryProjectId == projectId).ToListAsync(ct);
        var hits = IterationRound2Logic.TriggeredKnowledge(entries, chapter.Number, context);
        var rules = await _db.WorldRules
            .Where(r => r.StoryProjectId == projectId && r.WriterVisible && r.RuleKind != "Truth")
            .Select(r => new { r.Title, r.IsLocked }).ToListAsync(ct);
        return Ok(ApiResponse<object>.Ok(new
        {
            chapter = chapter.Number, contextText = context,
            triggeredKnowledge = hits.Select(h => new
            {
                matchedKeyword = h.MatchedKeyword, entry = ToKnowledge(h.Entry)
            }),
            writerVisibleRules = rules,
            note = "仅 Confirmed+WriterVisible+有效区间内+关键词命中才注入；真相规则永不注入写手"
        }));
    }

    // ── ② 因果登记 ──────────────────────────────────────────────
    public sealed record CausalityRequest(Guid? CauseEventId, string? CauseText, string? EffectText);

    [HttpPost("events/{eventId:guid}/causality")]
    public async Task<ActionResult<ApiResponse<object>>> SetCausality(
        Guid projectId, Guid eventId, [FromBody] CausalityRequest req, CancellationToken ct)
    {
        var ev = await _db.ChapterEvents.FirstOrDefaultAsync(
            e => e.Id == eventId && e.StoryProjectId == projectId, ct);
        if (ev is null) return NotFound(ApiResponse<object>.Fail("事件不存在"));
        if (req.CauseEventId == eventId)
            return BadRequest(ApiResponse<object>.Fail("事件不能以自身为起因"));
        ev.CauseEventId = req.CauseEventId;
        ev.CauseText = req.CauseText;
        ev.EffectText = req.EffectText;
        ev.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return Ok(ApiResponse<object>.Ok(new { ev.Id, ev.CauseEventId, ev.CauseText, ev.EffectText }));
    }

    // ── ③ 盲读评审 + 重写门槛 ───────────────────────────────────
    public sealed record ReviewRequest(Guid ChapterId, string Reviewer, double Score,
        string? DimensionsJson, string? Issues, double Threshold = 9.0);

    [HttpPost("reviews")]
    public async Task<ActionResult<ApiResponse<object>>> AddReview(
        Guid projectId, [FromBody] ReviewRequest req, CancellationToken ct)
    {
        var chapter = await _db.Chapters.FirstOrDefaultAsync(
            c => c.Id == req.ChapterId && c.StoryProjectId == projectId, ct);
        if (chapter is null) return NotFound(ApiResponse<object>.Fail("章节不存在"));
        if (req.Score is < 0 or > 10) return BadRequest(ApiResponse<object>.Fail("分数须在 0-10"));
        var review = new BlindReview
        {
            StoryProjectId = projectId, ChapterId = chapter.Id, ChapterNumber = chapter.Number,
            Reviewer = req.Reviewer ?? "", Score = req.Score,
            DimensionsJson = req.DimensionsJson, Issues = req.Issues, Threshold = req.Threshold
        };
        _db.BlindReviews.Add(review);
        await _db.SaveChangesAsync(ct);
        return Ok(ApiResponse<object>.Ok(new
        {
            review.Id, chapter = review.ChapterNumber, review.Score,
            passed = review.Score >= review.Threshold
        }));
    }

    public sealed record RewriteGateRequest(double OldScore, double NewScore,
        double Threshold = 9.0, double MinImprovement = 0.3);

    [HttpPost("reviews/evaluate-rewrite")]
    public ActionResult<ApiResponse<object>> EvaluateRewrite([FromBody] RewriteGateRequest req)
    {
        var gate = IterationRound2Logic.EvaluateRewrite(
            req.OldScore, req.NewScore, req.Threshold, req.MinImprovement);
        return Ok(ApiResponse<object>.Ok(new { adopt = gate.Adopt, reason = gate.Reason }));
    }

    // ── ④ 定稿回写（产待确认台账 + 出场章号，幂等去重）──────────
    [HttpPost("chapters/{chapterId:guid}/writeback")]
    public async Task<ActionResult<ApiResponse<object>>> Writeback(
        Guid projectId, Guid chapterId, CancellationToken ct)
    {
        var chapter = await _db.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapterId && c.StoryProjectId == projectId, ct);
        if (chapter is null) return NotFound(ApiResponse<object>.Fail("章节不存在"));
        if (string.IsNullOrWhiteSpace(chapter.FinalText))
            return BadRequest(ApiResponse<object>.Fail("本章无定稿，先定稿再回写"));
        var characters = await _db.Characters.Where(c => c.StoryProjectId == projectId).ToListAsync(ct);
        var (appeared, candidates) = IterationRound2Logic.ExtractWriteback(
            chapter.FinalText, characters.Select(c => c.Name).ToList(), chapter.Number);
        foreach (var c in characters.Where(c => appeared.Contains(c.Name)))
            if (c.LastAppearanceChapter is null || c.LastAppearanceChapter < chapter.Number)
                c.LastAppearanceChapter = chapter.Number;
        var existing = await _db.KnowledgeEntries
            .Where(k => k.StoryProjectId == projectId && k.SourceChapterNumber == chapter.Number)
            .Select(k => k.Fact).ToListAsync(ct);
        var added = 0;
        foreach (var cand in candidates.Where(c => !existing.Contains(c.Fact)))
        {
            _db.KnowledgeEntries.Add(new KnowledgeEntry
            {
                StoryProjectId = projectId, CharacterName = cand.CharacterName,
                CharacterId = characters.FirstOrDefault(c => c.Name == cand.CharacterName)?.Id,
                FactKey = cand.FactKey, Fact = cand.Fact, Keywords = cand.Keywords,
                ValidFromChapter = chapter.Number, SourceChapterNumber = chapter.Number,
                Confidence = cand.Confidence, Status = "Pending", WriterVisible = true
            });
            added++;
        }
        await _db.SaveChangesAsync(ct);
        var message = added > 0
            ? $"回写完成：新增 {added} 条待确认台账，请在①知识台账确认/驳回（确认后才参与触发注入）。"
            : candidates.Count > 0
                ? $"回写完成：抽到 {candidates.Count} 条状态句，但均已登记过（幂等去重），无新增待确认条目。"
                : appeared.Count > 0
                    ? $"回写完成：识别出场角色 {string.Join("、", appeared)}，但定稿中未命中状态词（受伤/体温/发现等），无新增待确认条目；如需登记请用①手工登记。"
                    : "回写完成：定稿中未识别到已登记角色出场，也未命中状态词，无新增待确认条目；请先在角色库登记角色，或用①手工登记台账。";
        return Ok(ApiResponse<object>.Ok(new
        {
            chapter = chapter.Number, appeared, pendingAdded = added,
            candidatesFound = candidates.Count, message,
            note = "回写条目为 Pending，作者确认后才参与触发注入"
        }));
    }

    // ── ⑥ 段落局部重写（只改草稿，先快照；替换文本由作者/作者agent提供）──
    public sealed record ParagraphRewriteRequest(int ParagraphIndex, string Replacement);

    [HttpPost("chapters/{chapterId:guid}/paragraph-rewrite")]
    public async Task<ActionResult<ApiResponse<object>>> ParagraphRewrite(
        Guid projectId, Guid chapterId, [FromBody] ParagraphRewriteRequest req, CancellationToken ct)
    {
        var chapter = await _db.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapterId && c.StoryProjectId == projectId, ct);
        if (chapter is null) return NotFound(ApiResponse<object>.Fail("章节不存在"));
        if (string.IsNullOrWhiteSpace(chapter.DraftText))
            return BadRequest(ApiResponse<object>.Fail("本章无草稿，段落重写只作用于草稿"));
        var paragraphs = IterationRound2Logic.Paragraphs(chapter.DraftText);
        if (req.ParagraphIndex < 0 || req.ParagraphIndex >= paragraphs.Count)
            return BadRequest(ApiResponse<object>.Fail($"段落序号越界（共 {paragraphs.Count} 段）"));
        var snapshot = Snapshot(projectId, chapter, "Draft", $"段落重写前自动快照（第{req.ParagraphIndex + 1}段）");
        _db.ChapterTextVersions.Add(snapshot);
        var oldParagraph = paragraphs[req.ParagraphIndex];
        paragraphs[req.ParagraphIndex] = req.Replacement.Trim();
        chapter.DraftText = string.Join("\n\n", paragraphs);
        await _db.SaveChangesAsync(ct);
        return Ok(ApiResponse<object>.Ok(new
        {
            snapshotId = snapshot.Id, paragraphIndex = req.ParagraphIndex,
            oldParagraph, newParagraph = paragraphs[req.ParagraphIndex],
            note = "已先快照原草稿；定稿未动"
        }));
    }

    // ── ⑦ 版本库 ────────────────────────────────────────────────
    private ChapterTextVersion Snapshot(Guid projectId, Chapter chapter, string source, string label)
    {
        var text = source == "Final" ? chapter.FinalText ?? "" : chapter.DraftText ?? "";
        return new ChapterTextVersion
        {
            StoryProjectId = projectId, ChapterId = chapter.Id, Source = source,
            Label = label, Text = text, TextHash = IterationRound2Logic.Hash(text)
        };
    }

    public sealed record SnapshotRequest(string Source, string Label);

    [HttpPost("chapters/{chapterId:guid}/versions")]
    public async Task<ActionResult<ApiResponse<object>>> CreateVersion(
        Guid projectId, Guid chapterId, [FromBody] SnapshotRequest req, CancellationToken ct)
    {
        var chapter = await _db.Chapters.FirstOrDefaultAsync(
            c => c.Id == chapterId && c.StoryProjectId == projectId, ct);
        if (chapter is null) return NotFound(ApiResponse<object>.Fail("章节不存在"));
        var source = req.Source == "Final" ? "Final" : "Draft";
        var version = Snapshot(projectId, chapter, source, req.Label ?? "");
        if (version.Text.Length == 0)
            return BadRequest(ApiResponse<object>.Fail($"{source} 为空，无可快照"));
        _db.ChapterTextVersions.Add(version);
        await _db.SaveChangesAsync(ct);
        return Ok(ApiResponse<object>.Ok(ToVersion(version)));
    }

    [HttpGet("chapters/{chapterId:guid}/versions")]
    public async Task<ActionResult<ApiResponse<object>>> ListVersions(
        Guid projectId, Guid chapterId, CancellationToken ct)
    {
        var versions = await _db.ChapterTextVersions
            .Where(v => v.StoryProjectId == projectId && v.ChapterId == chapterId)
            .OrderByDescending(v => v.CreatedAt).ToListAsync(ct);
        return Ok(ApiResponse<object>.Ok(versions.Select(ToVersion)));
    }

    private static object ToVersion(ChapterTextVersion v) => new
    {
        v.Id, v.ChapterId, v.Source, v.Label, length = v.Text.Length,
        hash = v.TextHash[..Math.Min(12, v.TextHash.Length)], v.CreatedAt
    };

    [HttpGet("versions/diff")]
    public async Task<ActionResult<ApiResponse<object>>> Diff(
        Guid projectId, [FromQuery] Guid a, [FromQuery] Guid b, CancellationToken ct)
    {
        var va = await _db.ChapterTextVersions.FirstOrDefaultAsync(
            v => v.Id == a && v.StoryProjectId == projectId, ct);
        var vb = await _db.ChapterTextVersions.FirstOrDefaultAsync(
            v => v.Id == b && v.StoryProjectId == projectId, ct);
        if (va is null || vb is null) return NotFound(ApiResponse<object>.Fail("版本不存在"));
        var lines = IterationRound2Logic.DiffParagraphs(va.Text, vb.Text);
        return Ok(ApiResponse<object>.Ok(new
        {
            a = ToVersion(va), b = ToVersion(vb),
            added = lines.Count(l => l.Kind == "added"),
            removed = lines.Count(l => l.Kind == "removed"),
            lines = lines.Where(l => l.Kind != "same")
                .Select(l => new { l.Kind, l.OldIndex, l.NewIndex, text = Truncate(l.Text) })
        }));
    }
    private static string Truncate(string s) => s.Length > 200 ? s[..200] + "…" : s;

    public sealed record RollbackRequest(string Target, bool ConfirmFinal = false);

    [HttpPost("versions/{versionId:guid}/rollback")]
    public async Task<ActionResult<ApiResponse<object>>> Rollback(
        Guid projectId, Guid versionId, [FromBody] RollbackRequest req, CancellationToken ct)
    {
        var version = await _db.ChapterTextVersions.FirstOrDefaultAsync(
            v => v.Id == versionId && v.StoryProjectId == projectId, ct);
        if (version is null) return NotFound(ApiResponse<object>.Fail("版本不存在"));
        var chapter = await _db.Chapters.FirstOrDefaultAsync(
            c => c.Id == version.ChapterId && c.StoryProjectId == projectId, ct);
        if (chapter is null) return NotFound(ApiResponse<object>.Fail("章节不存在"));
        var target = req.Target == "Final" ? "Final" : "Draft";
        if (target == "Final" && !req.ConfirmFinal)
            return BadRequest(ApiResponse<object>.Fail("回滚到定稿需 ConfirmFinal=true 二次确认"));
        var backup = Snapshot(projectId, chapter, target, $"回滚前自动快照（目标版本 {version.Label}）");
        if (backup.Text.Length > 0) _db.ChapterTextVersions.Add(backup);
        if (target == "Final") chapter.FinalText = version.Text;
        else chapter.DraftText = version.Text;
        await _db.SaveChangesAsync(ct);
        return Ok(ApiResponse<object>.Ok(new
        {
            chapter = chapter.Number, target, backupId = backup.Text.Length > 0 ? backup.Id : (Guid?)null,
            note = "回滚前已快照当前文本，可再回滚回来"
        }));
    }
}

/// <summary>⑤ 脑暴启动：一段话 → 项目+默认大纲+主角卡+核心规则+章种子，作者再改。</summary>
[ApiController]
[Route("api/projects/brainstorm")]
public class BrainstormProjectController : ControllerBase
{
    private readonly MuseSpaceDbContext _db;
    public BrainstormProjectController(MuseSpaceDbContext db) => _db = db;
    private Guid? CurrentUserId =>
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public sealed record BrainstormRequest(string Braindump);

    [HttpPost]
    public async Task<ActionResult<ApiResponse<object>>> Create(
        [FromBody] BrainstormRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Braindump) || req.Braindump.Trim().Length < 10)
            return BadRequest(ApiResponse<object>.Fail("脑暴至少写一句话（≥10字）"));
        var draft = IterationRound2Logic.ParseBrainstorm(req.Braindump);
        var project = new StoryProject
        {
            Name = draft.Title, Genre = draft.Genre, Description = draft.Synopsis,
            UserId = CurrentUserId, OutlineType = "原创主线"
        };
        var outline = new StoryOutline
        {
            StoryProjectId = project.Id, Name = "默认大纲", IsDefault = true,
            OutlineSummary = draft.Synopsis, TargetChapterCount = draft.ChapterSeeds.Count
        };
        _db.StoryProjects.Add(project);
        _db.StoryOutlines.Add(outline);
        if (draft.Protagonist.Length > 0)
            _db.Characters.Add(new Character
            {
                StoryProjectId = project.Id, StoryOutlineId = outline.Id,
                Name = draft.Protagonist, Role = "主角", WriterVisible = true
            });
        if (draft.CoreRule.Length > 0)
            _db.WorldRules.Add(new WorldRule
            {
                StoryProjectId = project.Id, Title = "核心规则（脑暴抽取，待作者确认）",
                Description = draft.CoreRule, IsHardConstraint = true, WriterVisible = true
            });
        for (var i = 0; i < draft.ChapterSeeds.Count; i++)
            _db.Chapters.Add(new Chapter
            {
                StoryProjectId = project.Id, StoryOutlineId = outline.Id,
                Number = i + 1, Goal = draft.ChapterSeeds[i]
            });
        await _db.SaveChangesAsync(ct);
        return Ok(ApiResponse<object>.Ok(new
        {
            projectId = project.Id, outlineId = outline.Id, draft.Title, draft.Genre,
            draft.Protagonist, draft.CoreRule, chapterSeeds = draft.ChapterSeeds,
            note = "脑暴抽取为确定性草案，设定/规则/章种子均待作者确认修改"
        }));
    }
}
