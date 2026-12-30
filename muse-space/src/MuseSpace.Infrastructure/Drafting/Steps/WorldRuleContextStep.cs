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
            .OrderByDescending(r => r.IsLocked).ThenByDescending(r => r.Priority)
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

        string FormatRule(MuseSpace.Domain.Entities.WorldRule r) =>
            $"[{r.Category ?? "通用"}]{(r.IsHardConstraint ? "【强制】" : "")}{(r.IsLocked ? "【锁定规则】" : "")} {r.Title}：{r.Description}" +
            (string.IsNullOrWhiteSpace(r.Boundary) ? "" : $" 边界：{r.Boundary}") +
            (string.IsNullOrWhiteSpace(r.Exceptions) ? "" : $" 例外：{r.Exceptions}");
        var worldRuleLines = hardRules.Concat(softRules.Take(revealLevel <= ChapterRevealLevel.ForeshadowOnly ? 4 : 8))
            .Select(FormatRule)
            .ToList();
        foreach (var r in rules.Where(r => r.IsLocked))
            context.LockedRules.Add((r.Title, r.ForbiddenPhrases));
        foreach (var r in rules.Where(r => r.IsLocked || r.IsHardConstraint))
            context.RuleAnchors.Add((r.Title, r.Description, r.Boundary));

        context.PromptVariables["world_rules"] = string.Join("\n", worldRuleLines);
        // 作者标记写手可见的子集经 OriginalEvidence 注入写手；全量仍只进评审。
        var writerLines = hardRules.Concat(softRules.Take(revealLevel <= ChapterRevealLevel.ForeshadowOnly ? 4 : 8))
            .Where(r => r.WriterVisible && r.RuleKind != "Truth")
            .OrderByDescending(r => r.IsLocked)
            .Select(FormatRule)
            .ToList();
        var writerText = string.Join("\n", writerLines);
        const int writerBudgetChars = 4000;
        if (writerText.Length > writerBudgetChars)
        {
            writerText = writerText[..writerBudgetChars];
            context.Trace?.MaterialNotes.Add($"写手可见世界规则超预算已截断至 {writerBudgetChars} 字（共 {writerLines.Count} 条）。");
        }
        if (writerLines.Count > 0)
        {
            context.OriginalEvidence["world_rules"] = writerText;
            context.Trace?.MaterialNotes.Add($"已注入作者标记写手可见的世界规则 {writerLines.Count} 条；未标记规则仅供评审。");
        }
        _logger.LogDebug("世界规则注入: {Count} 条, 揭示等级={Level}", worldRuleLines.Count, revealLevel);
        return true;
    }
}
