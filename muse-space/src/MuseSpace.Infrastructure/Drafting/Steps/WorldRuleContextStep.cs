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

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        var contract = context.Contract!;
        var rules = await _worldRuleRepo.GetByProjectAsync(contract.ProjectId, ct);

        rules = rules.Where(r => r.SourceNovelId is null
            || (contract.GenerationMode != GenerationMode.Original && r.SourceNovelId == contract.SourceNovelId))
            .OrderByDescending(r => r.Priority)
            .ToList();
        var hardRules = rules.Where(r => r.IsHardConstraint);
        var softRules = rules.Where(r => !r.IsHardConstraint);
        var revealLevel = contract.AllowedRevealLevel;

        if (revealLevel is ChapterRevealLevel.DailyOnly or ChapterRevealLevel.ForeshadowOnly)
        {
            var allowedCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "社会制度", "社会", "制度", "日常", "组织", "地理", "历史" };
            softRules = softRules.Where(r => r.Category is not null && allowedCategories.Contains(r.Category));
        }

        var worldRuleLines = hardRules.Concat(softRules.Take(revealLevel <= ChapterRevealLevel.ForeshadowOnly ? 4 : 8))
            .Select(r => $"[{r.Category ?? "通用"}]{(r.IsHardConstraint ? "【强制】" : "")} {r.Title}：{r.Description}")
            .ToList();

        context.PromptVariables["world_rules"] = string.Join("\n", worldRuleLines);
        _logger.LogDebug("世界规则注入: {Count} 条, 揭示等级={Level}", worldRuleLines.Count, revealLevel);
        return true;
    }
}
