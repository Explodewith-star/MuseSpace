using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Memory;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Domain.Enums;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S2-4 (Order=35): 加载原著片段 + 续写/支线模式上下文（条件激活）。
/// </summary>
public sealed class NovelContextStep : IDraftPipelineStep
{
    public string Name => "NovelContext";
    public int Order => 35;

    private const int NovelTopK = 5;
    private const double NovelSimilarityThreshold = 0.3;
    private const int NovelSnippetMaxChars = 800;
    private const int NovelContextTotalCharBudget = 3000;

    private readonly INovelMemorySearchService _novelSearch;
    private readonly INovelChunkRepository _novelChunkRepo;
    private readonly INovelRepository _novelRepo;
    private readonly INovelCharacterSnapshotRepository _snapshotRepo;
    private readonly ILogger<NovelContextStep> _logger;

    public NovelContextStep(
        INovelMemorySearchService novelSearch,
        INovelChunkRepository novelChunkRepo,
        INovelRepository novelRepo,
        INovelCharacterSnapshotRepository snapshotRepo,
        ILogger<NovelContextStep> logger)
    {
        _novelSearch = novelSearch;
        _novelChunkRepo = novelChunkRepo;
        _novelRepo = novelRepo;
        _snapshotRepo = snapshotRepo;
        _logger = logger;
    }

    public bool ShouldExecute(DraftPipelineContext context)
    {
        var contract = context.Contract;
        return contract is not null && contract.GenerationMode != GenerationMode.Original;
    }

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        var contract = context.Contract!;

        // ── 通用原著语义检索（所有非原创模式） ──
        if (!string.IsNullOrWhiteSpace(contract.SceneGoal))
        {
            try
            {
                var results = await _novelSearch.SearchAsync(
                    contract.ProjectId, contract.SceneGoal, topK: NovelTopK, ct: ct);
                var injected = new List<string>();
                int totalChars = 0;
                foreach (var r in results.Where(r => r.Similarity > NovelSimilarityThreshold))
                {
                    var snippet = Truncate(r.Content, NovelSnippetMaxChars);
                    if (totalChars + snippet.Length > NovelContextTotalCharBudget) break;
                    injected.Add(snippet);
                    totalChars += snippet.Length;
                }
                context.PromptVariables["novel_context"] = string.Join("\n\n---\n\n", injected);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "原著片段检索失败");
            }
        }

        // ── Mode Header ──
        context.PromptVariables["generation_mode_header"] = contract.GenerationMode switch
        {
            GenerationMode.ContinueFromOriginal =>
                "【创作模式：原著续写】本章为导入原著的后续延伸，请在原著结局基础上自然衔接。",
            GenerationMode.SideStoryFromOriginal =>
                "【创作模式：支线番外】本章为原著衍生支线/番外，角色与世界观遵循原著设定。",
            GenerationMode.ExpandOrRewrite =>
                "【创作模式：扩写/改写】本章对既有内容进行扩展或再创作，保持叙事连贯性。",
            _ => string.Empty
        };

        // ── Divergence Policy ──
        context.PromptVariables["divergence_policy"] = contract.DivergencePolicy switch
        {
            DivergencePolicy.StrictCanon =>
                "⚠️ 严格正典约束：禁止改写原著已确定的事实、结局与人物关系，所有新增情节须在原著框架内。",
            DivergencePolicy.SoftCanon =>
                "提示（软正典）：允许局部补写与细节扩展，但不得推翻原著关键设定与人物命运。",
            DivergencePolicy.AlternateTimeline =>
                "声明（平行线）：本章为平行宇宙架空情节，可在合理范围内偏离原著走向。",
            _ => string.Empty
        };

        // ── 续写/支线特定上下文 ──
        if (contract.SourceNovelId.HasValue)
        {
            try
            {
                await LoadModeSpecificContextAsync(context, contract, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "模式上下文加载失败 (novel={NovelId})", contract.SourceNovelId);
            }
        }

        return true;
    }

    private async Task LoadModeSpecificContextAsync(
        DraftPipelineContext context, ChapterContract contract, CancellationToken ct)
    {
        var novelId = contract.SourceNovelId!.Value;

        // 预生成摘要
        var novel = await _novelRepo.GetByIdAsync(novelId, ct);
        if (novel is not null)
        {
            var endingParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(novel.EndingSummary))
                endingParts.Add($"结局摘要：{novel.EndingSummary}");
            if (!string.IsNullOrWhiteSpace(novel.StyleSummary))
                context.PromptVariables["novel_style_summary"] = novel.StyleSummary;

            // 角色末态
            var snapshots = await _snapshotRepo.GetByNovelAsync(novelId, ct);
            if (snapshots.Count > 0)
            {
                context.PromptVariables["novel_character_end_states"] = string.Join("\n",
                    snapshots.Select(s => $"【{s.CharacterName}】{(s.IsIrreversible ? "★ " : "")}{s.EndingState}"));
            }

            if (contract.GenerationMode == GenerationMode.ContinueFromOriginal)
            {
                // 续写：摘要 + tail 锚点
                if (!string.IsNullOrWhiteSpace(novel.EndingSummary))
                {
                    var allChunks = (await _novelChunkRepo.GetByNovelAsync(novelId, ct))
                        .OrderBy(c => c.ChunkIndex).ToList();
                    var anchor = allChunks.TakeLast(1)
                        .Select(c => Truncate(c.Content, NovelSnippetMaxChars)).ToList();
                    endingParts.AddRange(anchor);
                }
                else
                {
                    // 无摘要降级：语义检索 + tail 混合
                    var semanticResults = await _novelSearch.SearchByNovelAsync(
                        novelId, contract.SceneGoal ?? "", topK: 4, ct: ct);
                    var allChunks = (await _novelChunkRepo.GetByNovelAsync(novelId, ct))
                        .OrderBy(c => c.ChunkIndex).ToList();
                    var tailSnippets = allChunks.TakeLast(2)
                        .Select(c => Truncate(c.Content, NovelSnippetMaxChars)).ToList();
                    var semanticSnippets = semanticResults
                        .Where(r => r.Similarity > NovelSimilarityThreshold)
                        .Select(r => Truncate(r.Content, NovelSnippetMaxChars)).ToList();
                    endingParts.AddRange(tailSnippets.Concat(semanticSnippets).Distinct().Take(5));
                }
                context.PromptVariables["novel_ending"] = string.Join("\n\n---\n\n", endingParts);
            }
            else if (contract.GenerationMode == GenerationMode.SideStoryFromOriginal)
            {
                // 支线：按范围或主题检索
                var branchParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(contract.BranchTopic))
                    branchParts.Add($"番外主题：{contract.BranchTopic}");

                if (contract.SourceRangeStart.HasValue || contract.SourceRangeEnd.HasValue)
                {
                    var allChunks = (await _novelChunkRepo.GetByNovelAsync(novelId, ct))
                        .OrderBy(c => c.ChunkIndex).ToList();
                    var start = contract.SourceRangeStart ?? 0;
                    var end = contract.SourceRangeEnd ?? Math.Min(start + 5, allChunks.Count);
                    branchParts.AddRange(allChunks
                        .Skip(start).Take(Math.Max(0, end - start)).Take(5)
                        .Select(c => Truncate(c.Content, NovelSnippetMaxChars)));
                }
                else
                {
                    var query = !string.IsNullOrWhiteSpace(contract.BranchTopic)
                        ? contract.BranchTopic : (contract.SceneGoal ?? "");
                    var results = await _novelSearch.SearchByNovelAsync(novelId, query, topK: 5, ct: ct);
                    branchParts.AddRange(results
                        .Where(r => r.Similarity > NovelSimilarityThreshold)
                        .Select(r => Truncate(r.Content, NovelSnippetMaxChars)));
                }
                context.PromptVariables["branch_context"] = string.Join("\n\n---\n\n", branchParts);
                context.PromptVariables["novel_ending"] = string.Join("\n\n---\n\n", endingParts);
            }
        }
    }

    private static string Truncate(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars) return text;
        return text[..maxChars] + "…";
    }
}
