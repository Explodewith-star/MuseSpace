using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Api.Authorization;
using MuseSpace.Contracts.Common;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Controllers;

/// <summary>跨章复用检测 + 2026-12-30 三项生产检查（规则预埋/解释对白/神秘压迫感）：
/// 对项目全部定稿跑确定性统计（建议级，不阻断、不写建议表、不改正文）。</summary>
[ApiController]
[ProjectAccess]
[Route("api/projects/{projectId:guid}/repetition")]
public class RepetitionController : ControllerBase
{
    private readonly MuseSpaceDbContext _db;
    public RepetitionController(MuseSpaceDbContext db) => _db = db;

    [HttpGet]
    public async Task<ActionResult<ApiResponse<object>>> Get(Guid projectId, CancellationToken ct)
    {
        var chapters = await _db.Chapters
            .Where(c => c.StoryProjectId == projectId && c.FinalText != null && c.FinalText != "")
            .OrderBy(c => c.Number)
            .Select(c => new { c.Number, c.FinalText })
            .ToListAsync(ct);
        var characters = await _db.Characters
            .Where(c => c.StoryProjectId == projectId).ToListAsync(ct);
        var names = characters.Select(c => c.Name)
            .Concat(characters.Select(c => c.CurrentLocation).OfType<string>()).ToList();
        var corpus = chapters.Select(c => (c.Number, Text: c.FinalText!)).ToList();
        var hits = RepetitionDetector.Detect(corpus, names);
        // ①规则预埋：锁定/硬规则显形前物象埋点核查（全案定稿语料）
        var rules = await _db.WorldRules
            .Where(r => r.StoryProjectId == projectId && (r.IsLocked || r.IsHardConstraint))
            .Select(r => new { r.Title, r.Description, r.Boundary })
            .ToListAsync(ct);
        var rulePreembedding = RulePreembeddingDetector.Evaluate(
            rules.Select(r => new RulePreembeddingDetector.RuleInput(r.Title, r.Description, r.Boundary)), corpus);
        // ②解释对白：逐章说明书式对白标记与密度
        var dialogueReports = corpus
            .Select(c => ExpositoryDialogueDetector.AnalyzeChapter(c.Number, c.Text)).ToList();
        // ③神秘压迫感：逐章清单（恐怖场景章）
        var pressureReports = corpus
            .Select(c => (c.Number, Report: MysteryPressureChecklist.Evaluate(c.Text)))
            .Where(x => x.Report.Applicable).ToList();
        return Ok(ApiResponse<object>.Ok(new
        {
            chapterCount = chapters.Count,
            repetitions = hits.Select(h => new { phrase = h.Phrase, count = h.Count, chapters = h.Chapters }),
            signatureOveruse = SignatureActionDetector.Detect(characters,
                    chapters.Select(c => (c.Number, c.FinalText!)).ToList())
                .Select(o => new { character = o.CharacterName, phrase = o.Phrase, count = o.Count,
                    attributedCount = o.AttributedCount, chapters = o.Chapters,
                    budget = SignatureActionDetector.HighlightBudget }),
            rulePreembedding = rulePreembedding.Select(e => new
            {
                ruleTitle = e.RuleTitle, anchors = e.Anchors, revealChapter = e.RevealChapter,
                revealSentence = e.RevealSentence, planted = e.Planted,
                plantedChapter = e.PlantedChapter, plantedSentence = e.PlantedSentence, detail = e.Detail
            }),
            expositoryDialogue = dialogueReports
                .Where(r => r.FlaggedCount > 0)
                .Select(r => new
                {
                    chapter = r.Chapter, dialogueCount = r.DialogueCount, dialogueChars = r.DialogueChars,
                    flaggedCount = r.FlaggedCount, flaggedChars = r.FlaggedChars, density = r.Density,
                    needsAttention = ExpositoryDialogueDetector.NeedsAttention(r),
                    flags = r.Flags.Take(5).Select(f => new
                        { snippet = f.Snippet, length = f.Length, reasons = f.Reasons })
                }),
            mysteryPressure = pressureReports.Select(x => new
            {
                chapter = x.Number, passed = x.Report.PassedCount, total = x.Report.TotalCount,
                items = x.Report.Items.Select(i => new
                    { key = i.Key, label = i.Label, passed = i.Passed, evidence = i.Evidence, advice = i.Advice })
            })
        }));
    }
}
