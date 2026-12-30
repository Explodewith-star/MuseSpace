using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Api.Authorization;
using MuseSpace.Contracts.Common;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Controllers;

/// <summary>跨章复用检测：对项目全部定稿跑确定性 n-gram 统计（建议级，不阻断）。</summary>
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
        var hits = RepetitionDetector.Detect(
            chapters.Select(c => (c.Number, c.FinalText!)).ToList(), names);
        return Ok(ApiResponse<object>.Ok(new
        {
            chapterCount = chapters.Count,
            repetitions = hits.Select(h => new { phrase = h.Phrase, count = h.Count, chapters = h.Chapters }),
            signatureOveruse = SignatureActionDetector.Detect(characters,
                    chapters.Select(c => (c.Number, c.FinalText!)).ToList())
                .Select(o => new { character = o.CharacterName, phrase = o.Phrase, count = o.Count,
                    attributedCount = o.AttributedCount, chapters = o.Chapters,
                    budget = SignatureActionDetector.HighlightBudget })
        }));
    }
}
