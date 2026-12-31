using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// round3 修复① (Order=36)：知识台账触发注入接生成管线。
/// 仅 Confirmed + WriterVisible + 有效区间内 + 关键词命中本章计划上下文才注入写手提示词
/// （经 OriginalEvidence["knowledge_ledger"] → PromptCompileStep {{knowledge_ledger}}）。
/// WriterVisible=false 的真相条目永不注入；Pending/Rejected 不注入。
/// source-bound 专用路径（ApprovedStyleRules）保持隔离，不注入。
/// </summary>
public sealed class KnowledgeContextStep : IDraftPipelineStep
{
    public string Name => "KnowledgeContext";
    public int Order => 36;

    private readonly MuseSpaceDbContext _db;
    private readonly ILogger<KnowledgeContextStep> _logger;

    public KnowledgeContextStep(MuseSpaceDbContext db, ILogger<KnowledgeContextStep> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        var contract = context.Contract!;
        if (contract.ApprovedStyleRules is not null) return true; // source-bound 隔离路径不注入

        var entries = await _db.KnowledgeEntries
            .Where(k => k.StoryProjectId == contract.ProjectId
                        && k.Status == "Confirmed" && k.WriterVisible)
            .ToListAsync(ct);
        if (entries.Count == 0) return true;
        context.LedgerFacts.AddRange(entries.Select(e => (e.CharacterName, e.Fact)));

        // round4 增量去重：触发上下文只用本章计划文本，不再混入人物卡/规则等全量
        // 提示词变量（此前人名命中导致出场人物台账每章全量注入、回声进正文）。
        // 本章新生效条目由 TriggeredKnowledge 作为增量必注入，旧条目靠显式关键词命中计划。
        var contextText = string.Join("\n", new[]
        {
            contract.ChapterTitle, contract.SceneGoal, contract.PlanSummary,
            contract.Conflict, contract.EmotionCurve,
            string.Join("\n", contract.MustIncludePoints),
        }.Where(s => !string.IsNullOrWhiteSpace(s)));

        var hits = IterationRound2Logic.TriggeredKnowledge(entries, contract.ChapterNumber, contextText);
        if (hits.Count == 0)
        {
            context.Trace?.MaterialNotes.Add(
                $"知识台账已确认写手可见 {entries.Count} 条，本章无新增量且计划未触发关键词，未注入（增量去重）。");
            return true;
        }

        var ledgerText = IterationRound2Logic.FormatKnowledgeLedger(hits);
        context.OriginalEvidence["knowledge_ledger"] = ledgerText;
        context.PromptVariables["knowledge_ledger"] = ledgerText;
        context.Trace?.MaterialNotes.Add(
            $"已注入知识台账 {hits.Count} 条（本章增量 {hits.Count(h => h.IsIncrement)} 条、" +
            $"关键词触发 {hits.Count(h => !h.IsIncrement)} 条，注入 {ledgerText.Length} 字，含禁止复述指令）；" +
            "未确认/写手不可见（真相）条目未注入。");
        _logger.LogDebug("知识台账注入: {Count} 条, 章={Chapter}", hits.Count, contract.ChapterNumber);
        return true;
    }
}
