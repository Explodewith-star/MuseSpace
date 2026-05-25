using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Domain.Entities;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S2-4 (Order=33): 加载近期章节摘要 + 上一章结尾锚点 + 大纲/项目摘要。
/// </summary>
public sealed class ContinuityContextStep : IDraftPipelineStep
{
    public string Name => "ContinuityContext";
    public int Order => 33;

    private const int RecentChapterCount = 3;
    private const int PreviousChapterTailLength = 400;

    private readonly IChapterRepository _chapterRepo;
    private readonly IStoryOutlineRepository _outlineRepo;
    private readonly IStoryProjectRepository _projectRepo;
    private readonly ILogger<ContinuityContextStep> _logger;

    public ContinuityContextStep(
        IChapterRepository chapterRepo,
        IStoryOutlineRepository outlineRepo,
        IStoryProjectRepository projectRepo,
        ILogger<ContinuityContextStep> logger)
    {
        _chapterRepo = chapterRepo;
        _outlineRepo = outlineRepo;
        _projectRepo = projectRepo;
        _logger = logger;
    }

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        var contract = context.Contract!;
        var chapters = await _chapterRepo.GetByOutlineAsync(contract.ProjectId, contract.OutlineId, ct);
        var priorChapters = chapters
            .Where(c => c.Number < contract.ChapterNumber)
            .OrderByDescending(c => c.Number)
            .ToList();

        // ── 近期摘要（DraftSummary 优先） ──
        var summaries = priorChapters
            .Where(c => !string.IsNullOrWhiteSpace(c.DraftSummary) || !string.IsNullOrWhiteSpace(c.Summary))
            .Take(RecentChapterCount)
            .Select(c => $"第 {c.Number} 章《{c.Title ?? "无标题"}》…{c.DraftSummary ?? c.Summary}")
            .ToList();
        context.PromptVariables["recent_summaries"] = string.Join("\n", summaries);

        // ── 上一章结尾锚点 ──
        if (contract.ChapterNumber > 1)
        {
            var prevChapter = priorChapters.FirstOrDefault(c => c.Number == contract.ChapterNumber - 1);
            if (prevChapter is not null && !string.IsNullOrWhiteSpace(prevChapter.DraftText))
            {
                var tail = prevChapter.DraftText.Trim();
                var tailSnippet = tail.Length <= PreviousChapterTailLength
                    ? tail
                    : tail[^PreviousChapterTailLength..];
                context.PromptVariables["previous_chapter_tail"] =
                    $"【衔接指令】请从以下内容自然接续，不要重复上一章结尾：\n\n{tailSnippet}";
            }
        }

        // ── 项目摘要 ──
        var project = await _projectRepo.GetByIdAsync(contract.ProjectId, ct);
        if (project is not null)
        {
            context.PromptVariables["project_summary"] =
                $"《{project.Name}》{(project.Genre is not null ? $"【{project.Genre}】" : "")}：{project.Description}";
        }

        // ── 大纲摘要 ──
        var outline = await _outlineRepo.GetByIdAsync(contract.ProjectId, contract.OutlineId, ct);
        if (outline is not null)
        {
            var outlineSummary = BuildOutlineSummary(outline);
            if (!string.IsNullOrWhiteSpace(outlineSummary))
                context.PromptVariables["outline_summary"] = outlineSummary;
        }

        _logger.LogDebug("连贯性上下文注入: summaries={SumCount}, hasTail={HasTail}",
            summaries.Count, context.PromptVariables.ContainsKey("previous_chapter_tail"));
        return true;
    }

    private static string BuildOutlineSummary(StoryOutline outline)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(outline.Name)) parts.Add($"大纲：{outline.Name}");
        if (!string.IsNullOrWhiteSpace(outline.OutlineSummary)) parts.Add(outline.OutlineSummary);
        if (outline.TargetChapterCount.HasValue) parts.Add($"目标章数：{outline.TargetChapterCount}");
        return string.Join(" | ", parts);
    }
}
