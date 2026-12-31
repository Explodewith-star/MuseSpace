using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Drafting.Pipeline;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// Apply bounded replacements to the reviewed version, then review the entire result.
/// </summary>
public sealed class TargetedRepairStep : IDraftPipelineStep
{
    public string Name => "TargetedRepair";
    public int Order => 75;

    private readonly ILlmClient _llmClient;
    private readonly SemanticJudge _judge;
    private readonly ILogger<TargetedRepairStep> _logger;

    public TargetedRepairStep(ILlmClient llmClient, SemanticJudge judge, ILogger<TargetedRepairStep> logger)
    {
        _llmClient = llmClient;
        _judge = judge;
        _logger = logger;
    }

    public bool ShouldExecute(DraftPipelineContext context)
        => context.State == DraftState.Repairing
           && context.RepairRounds < context.MaxRepairRounds;

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        const string systemPrompt = """
            你是小说章节修复助手。只修改指令指出的问题，保留视角、人物、动作因果和揭示边界。
            只输出 JSON 对象 {"edits":[{"before":"原稿中可唯一定位的短句","after":"修正后短句"}]}。
            每处 before 必须连续逐字来自当前原稿，包含原标点。多处替换互不重叠，不得基于修改后的句子再次替换。
            核对替换前后相邻句子，避免段落重复、标点相撞、动作中断。不得把未标记的要点升级为逐字要求，不为修复而新增人物或改变设定。
            若需增补，请选原文唯一的相邻短句作 before，并在 after 保留该句和新增内容。禁止输出整篇正文。
            最多 6 处，所有替换按每处前后较长者累计不得超过全文三分之一且最多 1200 字。无法局部修正时返回 {"edits":[]}。
            """;

        var contract = context.Contract!;
        if(contract.IdentityPolicy is {Version:2})
        {
            context.ShouldAbort=true;context.RequiresReview=true;context.FailureCode="ROLE_PROTOCOL_REVISION_NOT_APPROVED";
            context.State=DraftState.Failed;return false;
        }
        string? Instruction(string? raw, IReadOnlyList<string> blockers)
        {
            if (contract.GenerationMode != Domain.Enums.GenerationMode.Original && contract.Disclosures is null) return raw;
            // Reviewer prose can reproduce hidden answers. Only pass known dimension names, never raw evidence.
            // round4 排序：删重/删元话语优先于续写凑字；命中复读时本轮不下达续写指令，
            // 删重后字数仍不足由下一轮 length_adequacy 单独触发，避免注水循环。
            var ordered = blockers
                .Where(d => !(d == "length_adequacy" && blockers.Contains("intra_repeat")))
                .OrderBy(d => d switch { "intra_repeat" => 0, "meta_discourse" => 1, "length_adequacy" => 9, _ => 5 });
            var issues = ordered.Select(dimension => dimension switch
            {
                "goal_adherence" => "核对场景目标和动作结果",
                "character_fidelity" => "核对行为主体与角色限制",
                "temporal_boundary" => "核对事件发生顺序",
                "continuity" => "核对前章衔接",
                "reveal_compliance" => "删除超出读者上限的解释",
                "must_include_points" => "核对必写要点",
                "count_identity" => "修正人数计数与生死身份：枚举人数与明示总数一致，已死者不得写成生还者",
                "summary_leak" => "删除大纲摘要句/剧透式上帝视角句，改写为当下场景的动作、对白与物象呈现",
                "opening_repeat" => "删除章首复读前章结尾的段落，从前章结束后的下一个新动作或回应起笔",
                "memory_misattribution" => "修正记忆串户：人物专属记忆只能归其本人，改写为该人物自己的独有细节",
                "meta_discourse" => "删除正文中的创作元话语与账目报数（爽点/压迫三源/体温账本/灯亮X/12/本章等幕后术语、同一体温数值反复报数），改写为当下场景的动作、对白与物象呈现；设定只进上下文不进正文",
                "intra_repeat" => "优先删重：删除章内同义复述的后段（保留首次出现），或改写为新动作/新信息；本轮不得靠续写复述凑字，删重后字数不足下一轮再扩充新场景细节",
                "length_adequacy" => $"正文篇幅不足，续写扩充场景细节至 {contract.TargetWordCountMin}-{contract.TargetWordCountMax} 字（增补新的动作对话环境，不复述已有段落、不新增人物不改变结局）",
                _ => null
            }).OfType<string>();
            return "对照作者允许的言行，限于原稿中的局部偏差。" + string.Join("。", issues);
        }
        string Focus(string? raw)
        {
            var indexes = context.RepairPointIndexes.Where(i => i >= 1 && i <= contract.MustIncludePoints.Count).Distinct().ToArray();
            return indexes.Length == 0 ? raw ?? "" :
                $"{raw}\n待修复要点编号：{string.Join("、", indexes)}。请逐一补足这些编号的缺项，保留已成立的其他动作和结果。";
        }
        var instruction = Focus(Instruction(context.ValidationIssues.LastOrDefault(), context.RepairDimensions));
        if (context.ParagraphReview is { } scope)
        {
            instruction += "\n只允许下列替换，before 必须等于引号内整段摘录，after 不得换行。纠正指定主体与动作结果，保留相邻动作。";
            foreach (var i in scope.Issues)
                instruction += $"\n第 {i.Paragraph} 段，第 {i.Point} 项，before「{i.Quote}」，目标：{contract.MustIncludePoints[i.Point - 1]}";
        }
        var failureReason = "草稿修复后仍未通过章节计划校验";
        var reviewUnavailable = false;

        while (context.RepairRounds < context.MaxRepairRounds)
        {
            var source = context.DraftText!;
            context.RepairRounds++;
            var userPrompt = $"""
                ## 修复指令
                {instruction}

                ## 章节目标和章纲概要
                {contract.SceneGoal}
                {contract.PlanSummary}
                {contract.Conflict}
                {contract.EmotionCurve}
                {string.Join("\n", contract.MustIncludePoints.Select((point, i) => $"{i + 1}. {AuthorRequirement.ForWriter(point)}"))}

                ## 本章边界
                {context.PromptVariables.GetValueOrDefault("chapter_boundary", contract.BoundaryInstruction)}

                ## 同一版本的约束与证据
                {context.RepairContext}

                ## 当前草稿
                {context.DraftText}
                """;

            var repairs = context.Trace?.Repairs;
            if (repairs is not null)
            {
                repairs.Add(new(context.RepairRounds, instruction, null, systemPrompt, userPrompt,
                    Domain.Entities.ChapterStoryText.Fingerprint(source)));
                if (context.SaveTraceAsync is not null)
                    await context.SaveTraceAsync(ct);
            }
            var result = await _llmClient.ChatAsync(systemPrompt, userPrompt, ct);
            var lengthBudget = context.RepairDimensions.Contains("length_adequacy")
                ? Math.Min(4000, (contract.TargetWordCountMax ?? contract.TargetWordCountMin ?? 2000) + 200) : (int?)null;
            var (updated, error) = DraftRepairPatch.Apply(source, result.Content, context.ParagraphReview, lengthBudget);
            if (updated is null || source != context.DraftText)
            {
                failureReason = (error ?? "待修复正文已变化。") + "已保留修改前的候选稿，请人工复核。";
                if (repairs is not null) repairs[^1] = repairs[^1] with { Error = failureReason };
                break;
            }

            if(contract.IdentityPolicy is { } policy && MuseSpace.Contracts.Chapters.ChapterIdentityPolicy.ValidateBody(policy,updated) is { Count:>0 } violations)
            {
                context.Trace?.StructuralIssues.AddRange(violations);
                context.ValidationIssues.AddRange(violations);
                context.ShouldAbort=true;context.FailureCode="IDENTITY_POLICY_HOLD";
                context.AbortReason=string.Join("；",violations);context.State=DraftState.Failed;
                if (repairs is not null) repairs[^1]=repairs[^1] with { Output=updated, Error=context.AbortReason };
                return false;
            }
            var previousSummary = context.DraftSummary;
            context.DraftText = updated;
            if (repairs is not null)
                repairs[^1] = repairs[^1] with { Output = updated };
            context.DraftSummary = null;
            ValidationVerdict verdict;
            var accepted = false;
            try
            {
                verdict = await _judge.JudgeAsync(contract, updated, ct, context.ReviewContext, context);
                if (context.ParagraphReview is not null && verdict.Passed)
                {
                    var audit = await ParagraphReviewStep.InspectAsync(_llmClient, context, updated, ct);
                    if (!audit.Complete || audit.Issues.Any(i => i.Kind != "style"))
                    {
                        failureReason = "修订稿未通过分段复核，保留原稿。";
                        reviewUnavailable = true;
                        break;
                    }
                }
                accepted = verdict.Passed && context.DraftText == updated;
            }
            finally
            {
                if (!accepted && context.ParagraphReview is not null && context.DraftText == updated)
                {
                    context.DraftText = source;
                    context.DraftSummary = previousSummary;
                    if (repairs is not null)
                        repairs[^1] = repairs[^1] with { Error = "修订未通过复核，候选已恢复为初稿。" };
                }
            }
            if (context.DraftText != source && context.DraftText != updated)
            {
                failureReason = "复核时正文版本发生变化，已停止自动修复。";
                break;
            }
            context.ValidationScores = verdict.Scores;
            _logger.LogInformation("草稿第 {Round} 次修复后校验: passed={Passed}", context.RepairRounds, verdict.Passed);

            if (accepted)
            {
                context.DraftValidated = true;
                context.State = DraftState.Validating;
                return true;
            }

            failureReason = verdict.ViolationEvidence ?? failureReason;
            reviewUnavailable = verdict.ReviewUnavailable;
            if (reviewUnavailable || context.ParagraphReview is not null) break;
            context.RepairPointIndexes = verdict.RepairIndexes();
            instruction = Focus(Instruction($"{verdict.ViolationEvidence}\n{verdict.RepairInstruction}".Trim(), verdict.BlockingDimensions));
        }

        context.RequiresReview = true;
        context.FailureCode = reviewUnavailable ? "VALIDATION_UNAVAILABLE" : "VALIDATION_REJECTED";
        context.ShouldAbort = true;
        context.AbortReason = failureReason;
        context.State = DraftState.Failed;
        return false;
    }
}
