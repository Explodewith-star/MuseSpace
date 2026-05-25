using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Domain.Enums;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S2-4 (Order=32): 加载世界规则（按揭示等级物理裁剪）。
/// </summary>
public sealed class WorldRuleContextStep : IDraftPipelineStep
{
    public string Name => "WorldRuleContext";
    public int Order => 32;

    private readonly IWorldRuleRepository _worldRuleRepo;
    private readonly ILogger<WorldRuleContextStep> _logger;

    public WorldRuleContextStep(IWorldRuleRepository worldRuleRepo, ILogger<WorldRuleContextStep> logger)
    {
        _worldRuleRepo = worldRuleRepo;
        _logger = logger;
    }

    public bool ShouldExecute(DraftPipelineContext context)
    {
        // 纯日常章节不注入任何世界规则
        var level = context.Contract?.AllowedRevealLevel;
        return level is null or > ChapterRevealLevel.DailyOnly;
    }

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        var contract = context.Contract!;
        var rules = await _worldRuleRepo.GetByProjectAsync(contract.ProjectId, ct);

        // 原创模式排除原著提取的规则
        if (contract.GenerationMode == GenerationMode.Original)
            rules = rules.Where(r => r.SourceNovelId == null).ToList();

        List<string> worldRuleLines;
        var revealLevel = contract.AllowedRevealLevel;

        if (revealLevel == ChapterRevealLevel.ForeshadowOnly)
        {
            // 铺垫章节：仅保留社会/日常类规则
            var allowedCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "社会制度", "社会", "制度", "日常", "组织", "地理", "历史" };
            worldRuleLines = rules
                .Where(r => r.Category is not null && allowedCategories.Contains(r.Category))
                .OrderByDescending(r => r.Priority)
                .Take(4)
                .Select(r => $"[{r.Category}] {r.Title}：{r.Description}")
                .ToList();
        }
        else
        {
            worldRuleLines = rules
                .OrderByDescending(r => r.Priority)
                .Take(8)
                .Select(r => $"[{r.Category ?? "通用"}]{(r.IsHardConstraint ? "【强制】" : "")} {r.Title}：{r.Description}")
                .ToList();
        }

        context.PromptVariables["world_rules"] = string.Join("\n", worldRuleLines);
        _logger.LogDebug("世界规则注入: {Count} 条, 揭示等级={Level}", worldRuleLines.Count, revealLevel);
        return true;
    }
}
