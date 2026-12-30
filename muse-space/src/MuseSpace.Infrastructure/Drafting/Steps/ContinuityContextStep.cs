using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Infrastructure.Persistence;
using MuseSpace.Contracts.Chapters;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S2-4 (Order=33): 加载近期章节摘要 + 上一章结尾锚点 + 大纲/项目摘要。
/// </summary>
public sealed partial class ContinuityContextStep : IDraftPipelineStep
{
    public string Name => "ContinuityContext";
    public int Order => 33;

    private const int RecentChapterCount = 3;
    private const int MaxEvidenceTokens = 2200;

    private readonly IChapterRepository _chapterRepo;
    private readonly IStoryOutlineRepository _outlineRepo;
    private readonly IStoryProjectRepository _projectRepo;
    private readonly ITokenCounter _tokenCounter;
    private readonly ILogger<ContinuityContextStep> _logger;
    private readonly MuseSpaceDbContext? _db;

    public ContinuityContextStep(
        IChapterRepository chapterRepo,
        IStoryOutlineRepository outlineRepo,
        IStoryProjectRepository projectRepo,
        ITokenCounter tokenCounter,
        ILogger<ContinuityContextStep> logger, MuseSpaceDbContext? db = null)
    {
        _chapterRepo = chapterRepo;
        _outlineRepo = outlineRepo;
        _projectRepo = projectRepo;
        _tokenCounter = tokenCounter;
        _logger = logger;
        _db = db;
    }

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        var contract = context.Contract!;
        if (contract.ContinuitySourcePolicy!=NativeFirstCaseApproval.Policy && contract.IdentityPolicy is {Version:2} roles &&
            LocalIdentityPolicyPin.RoleLifecycleExecution(contract.ProjectId,contract.OutlineId,contract.ChapterId,contract.ChapterNumber))
        {
            var scope=LocalDotPhases.ReadScope() ?? throw new LocalDotHoldException();
            if (!LocalDotPhases.HasSession || context.TaskId is not Guid task || _db is null ||
                !await StagedDerivedPublication.ValidateRolePriorChainAsync(_db,scope.Owner,scope.Project,scope.Outline,
                    scope.Chapter,scope.Number,roles,ct)) throw new LocalDotHoldException();
            var prior=(await _chapterRepo.GetByOutlineAsync(scope.Project,scope.Outline,ct))
                .Where(c=>c.Number<scope.Number).OrderBy(c=>c.Number).ToArray();
            var sources=prior.Select(c=>new SelectedPredecessorPin(c.Id,c.StoryOutlineId,c.Number,c.LastDraftTaskId!.Value,c.Version,
                ChapterStoryText.Fingerprint(c.FinalText!),ChapterStoryText.Fingerprint(c.DraftSummary!))).ToArray();
            if(sources.Length!=scope.Number-1) throw new LocalDotHoldException();
            DotLocalProofLedger.PinSources(scope,task,sources);
            context.Contract=contract with {SelectedPredecessors=sources};
            if(prior.LastOrDefault() is { } last)
            {
                context.PromptVariables["previous_chapter_tail"]=last.FinalText!;
                context.Contract=context.Contract with {ContinuationSource=new(last.Id,last.StoryOutlineId,last.Number,last.Title,true,
                   ChapterStoryText.Fingerprint(last.FinalText!))};
            }
            // No alternate summary, prior unselected prose, project/outline context or source fallback.
            return true;
        }
        if (contract.ContinuitySourcePolicy == NativeFirstCaseApproval.Policy)
        {
            var local = LocalDotPhases.ReadScope() ?? throw new LocalDotHoldException();
            var manifest = NativeFirstCaseApproval.ReadConfigured(local);
            if (!LocalDotPhases.HasSession || context.TaskId != manifest.ActiveBinding.TaskId || !manifest.MatchesSealedAdmission())
                throw new LocalDotHoldException();
            var pin = manifest.Value.Prior;
            var prior = pin.Length == 0 ? [] : (await _chapterRepo.GetByOutlineAsync(contract.ProjectId, contract.OutlineId, ct))
                .Where(c => c.Number < contract.ChapterNumber).OrderBy(c => c.Number).ToArray();
            if (prior.Length != pin.Length) throw new LocalDotHoldException();
            var sources = new List<SelectedPredecessorPin>();
            for (var i = 0; i < pin.Length; i++)
            {
                var p = prior[i]; var x = pin[i];
                if (p.Id != x.ChapterId || p.Version != x.Version || p.LastDraftTaskId != x.TaskId ||
                    p.Status != ChapterStatus.Finalized || p.FinalText is null || p.DraftSummary is null ||
                    NativeFirstCaseApproval.TextSha(p.FinalText) != x.FinalSha256 ||
                    NativeFirstCaseApproval.TextSha(p.DraftSummary) != x.SummarySha256) throw new LocalDotHoldException();
                sources.Add(new(p.Id,p.StoryOutlineId,p.Number,x.TaskId,p.Version,
                    ChapterStoryText.Fingerprint(p.FinalText),ChapterStoryText.Fingerprint(p.DraftSummary)));
            }
            DotLocalProofLedger.PinSources(local,manifest.ActiveBinding.TaskId,sources.ToArray());
            context.Contract = contract with { SelectedPredecessors = sources.ToArray() };
            if (prior.LastOrDefault() is { } last)
            {
                context.PromptVariables["previous_chapter_tail"] = last.FinalText!;
                context.Contract = context.Contract with { ContinuationSource = new(last.Id,last.StoryOutlineId,last.Number,
                    last.Title,true,ChapterStoryText.Fingerprint(last.FinalText!)) };
            }
            return true;
        }
        if (contract.ContinuitySourcePolicy == ChapterContract.BlankFirstChapter)
        {
            // Do not query prior chapters or follow PreviousOutlineId on this explicit route.
            context.Trace?.MaterialNotes.Add("空白首章承接策略：不读取同纲前章或前纲旧文与摘要。");
            return true;
        }
        var chapters = await _chapterRepo.GetByOutlineAsync(contract.ProjectId, contract.OutlineId, ct);
        var outline = await _outlineRepo.GetByIdAsync(contract.ProjectId, contract.OutlineId, ct);
        var priorChapters = chapters
            .Where(c => c.Number < contract.ChapterNumber)
            .OrderByDescending(c => c.Number)
            .ToList();

        if (LocalDotPhases.HasSession)
        {
            var local = LocalDotPhases.ReadScope() ?? throw new LocalDotHoldException();
            if (context.TaskId is not Guid task || task == Guid.Empty || local.Chapter != contract.ChapterId
                || local.Project != contract.ProjectId || local.Outline != contract.OutlineId || local.Number != contract.ChapterNumber
                || outline?.Mode != GenerationMode.Original || outline.PreviousOutlineId is not null
                || outline.SourceNovelId is not null || priorChapters.Count != contract.ChapterNumber - 1)
                throw new LocalDotHoldException();
            var sources = new List<SelectedPredecessorPin>();
            foreach (var c in priorChapters.OrderBy(c => c.Number))
            {
                if (c.Status != ChapterStatus.Finalized || string.IsNullOrWhiteSpace(c.FinalText)
                    || c.DraftText != c.FinalText || c.LastDraftTaskId is not Guid selectedTask ||
                    selectedTask == Guid.Empty || c.Version == 0 || string.IsNullOrWhiteSpace(c.DraftSummary))
                    throw new LocalDotHoldException();
                sources.Add(new(c.Id, c.StoryOutlineId, c.Number, selectedTask, c.Version,
                    ChapterStoryText.Fingerprint(c.FinalText), ChapterStoryText.Fingerprint(c.DraftSummary)));
            }
            var pinned = sources.ToArray();
            DotLocalProofLedger.PinSources(local, task, pinned);
            contract = contract with { SelectedPredecessors = pinned };
            context.Contract = contract;
        }

        // A planning summary is not evidence of what happened in the preceding chapter.
        var summaries = priorChapters
            .Where(c => !string.IsNullOrWhiteSpace(c.DraftSummary) && ChapterStoryText.Matches(c, null))
            .Take(RecentChapterCount)
            .Select(c => $"第 {c.Number} 章《{c.Title ?? "无标题"}》…{c.DraftSummary}")
            .ToList();
        context.PromptVariables["recent_summaries"] = string.Join("\n", summaries);

        if (contract.GenerationMode == GenerationMode.Original && contract.Disclosures is null)
        {
            // A matching draft version alone does not establish that a generated summary is grounded.
            context.OriginalEvidence["recent_summaries"] = string.Join("\n", priorChapters
                .Where(c => !string.IsNullOrWhiteSpace(c.DraftSummary) && ChapterStoryText.Matches(c, null))
                .Take(RecentChapterCount)
                .Where(c => ChapterStoryText.GetCurrent(c)?.Contains(c.DraftSummary!.Trim(), StringComparison.Ordinal) == true)
                .Select(c => $"第 {c.Number} 章正文摘录：{c.DraftSummary!.Trim()}"));
        }

        var previous = priorChapters.FirstOrDefault();
        if (previous is null && outline?.Mode == GenerationMode.Original && !LocalDotPhases.HasSession)
            previous = await FindPreviousOutlineChapterAsync(outline, ct);

        if (previous is not null && ChapterStoryText.GetCurrent(previous) is { } text && !string.IsNullOrWhiteSpace(text))
        {
            var isFinal = !string.IsNullOrWhiteSpace(previous.FinalText);
            var limit = Math.Min(MaxEvidenceTokens, context.Budget?.PreviousChapterTail ?? MaxEvidenceTokens);
            var evidence = SelectEvidence(text.Trim(), contract, limit);
            context.Contract = contract with
            {
                ContinuationSource = new(previous.Id, previous.StoryOutlineId, previous.Number, previous.Title,
                    isFinal, ChapterStoryText.Fingerprint(text))
            };
            context.PromptVariables["previous_chapter_tail"] =
                $"第 {previous.Number} 章《{previous.Title ?? "无标题"}》（{(isFinal ? "定稿" : "草稿")}）\n\n{evidence}";
        }

        // ── 项目摘要 ──
        var project = await _projectRepo.GetByIdAsync(contract.ProjectId, ct);
        if (project is not null)
        {
            context.PromptVariables["project_summary"] =
                $"《{project.Name}》{(project.Genre is not null ? $"【{project.Genre}】" : "")}：{project.Description}";
            context.PromptVariables["narrative_perspective"] = project.NarrativePerspective ?? string.Empty;
        }

        // ── 大纲摘要 ──
        if (outline is not null)
        {
            var outlineSummary = BuildOutlineSummary(outline);
            if (!string.IsNullOrWhiteSpace(outlineSummary))
            {
                context.PromptVariables["outline_summary"] = outlineSummary;
                if (outline.WriterVisible && contract.GenerationMode == GenerationMode.Original && contract.Disclosures is null)
                {
                    context.OriginalEvidence["outline_summary"] = outlineSummary.Length > 2000
                        ? outlineSummary[..2000] : outlineSummary;
                    context.Trace?.MaterialNotes.Add("已注入作者标记写手可见的大纲概要" +
                        (outlineSummary.Length > 2000 ? "（超预算截断至 2000 字）" : "") + "。");
                }
            }
        }

        _logger.LogDebug("连贯性上下文注入: summaries={SumCount}, hasTail={HasTail}",
            summaries.Count, context.PromptVariables.ContainsKey("previous_chapter_tail"));
        return true;
    }

    private async Task<Chapter?> FindPreviousOutlineChapterAsync(StoryOutline outline, CancellationToken ct)
    {
        var visited = new HashSet<Guid> { outline.Id };
        var previousId = outline.PreviousOutlineId;
        while (previousId is Guid id && visited.Add(id))
        {
            var previous = await _outlineRepo.GetByIdAsync(outline.StoryProjectId, id, ct);
            if (previous is null || previous.Mode != outline.Mode || previous.ChainId != outline.ChainId)
                return null;

            var chapters = await _chapterRepo.GetByOutlineAsync(outline.StoryProjectId, id, ct);
            var last = chapters.MaxBy(chapter => chapter.Number);
            if (last is not null) return last;
            previousId = previous.PreviousOutlineId;
        }

        return null;
    }

    private string SelectEvidence(string text, ChapterContract contract, int tokenLimit)
    {
        if (_tokenCounter.CountTokens(text) <= tokenLimit) return text;

        var paragraphs = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var selected = new SortedSet<int>();
        var remaining = tokenLimit;
        var closingBudget = tokenLimit * 2 / 3;
        for (var i = paragraphs.Length - 1; i >= 0; i--)
        {
            var size = _tokenCounter.CountTokens(paragraphs[i]) + 3;
            if (size > closingBudget) break;
            selected.Add(i);
            closingBudget -= size;
            remaining -= size;
        }

        if (selected.Count == 0)
            return TakeTail(text, tokenLimit);

        var terms = SearchTerms(string.Join("\n", new[] { contract.SceneGoal, contract.PlanSummary, contract.Conflict }
            .Concat(contract.MustIncludePoints)));
        var related = Enumerable.Range(0, selected.Min)
            .Select(i => (Index: i, Score: terms.Count(term => paragraphs[i].Contains(term, StringComparison.OrdinalIgnoreCase))))
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .ThenByDescending(item => item.Index);
        foreach (var item in related)
        {
            var size = _tokenCounter.CountTokens(paragraphs[item.Index]) + 3;
            if (size > remaining) continue;
            selected.Add(item.Index);
            remaining -= size;
        }

        var snippets = new List<string>();
        var previousIndex = -1;
        foreach (var index in selected)
        {
            if (index > previousIndex + 1) snippets.Add("…");
            snippets.Add(paragraphs[index]);
            previousIndex = index;
        }
        return string.Join("\n\n", snippets);
    }

    private string TakeTail(string text, int tokenLimit)
    {
        var low = 0;
        var high = text.Length;
        while (low < high)
        {
            var position = low + (high - low) / 2;
            if (_tokenCounter.CountTokens(text[position..]) > tokenLimit) low = position + 1;
            else high = position;
        }

        if (low < text.Length && char.IsLowSurrogate(text[low])) low++;
        return text[low..].TrimStart();
    }

    private static HashSet<string> SearchTerms(string plan)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match run in SearchRuns().Matches(plan))
        {
            if (char.IsAscii(run.Value[0])) terms.Add(run.Value);
            else
            {
                for (var i = 0; i < run.Length - 1; i++)
                    terms.Add(run.Value.Substring(i, 2));
            }
        }
        return terms;
    }

    [GeneratedRegex(@"[\u3400-\u9FFF]{2,}|[A-Za-z0-9]{3,}")]
    private static partial Regex SearchRuns();

    private static string BuildOutlineSummary(StoryOutline outline)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(outline.Name)) parts.Add($"大纲：{outline.Name}");
        if (!string.IsNullOrWhiteSpace(outline.OutlineSummary)) parts.Add(outline.OutlineSummary);
        if (outline.TargetChapterCount.HasValue) parts.Add($"目标章数：{outline.TargetChapterCount}");
        return string.Join(" | ", parts);
    }
}
