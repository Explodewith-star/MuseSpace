using System.Text.Json;
using Microsoft.Extensions.Configuration;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Jobs.Internal;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>Plan from the compiled writer view only. A suggestion never becomes chapter evidence.</summary>
public sealed class ScenePlanStep(IConfiguration configuration, ILlmClient client, ITokenCounter counter) : IDraftPipelineStep
{
    public string Name => "ScenePlan";
    public int Order => 45;

    public bool ShouldExecute(DraftPipelineContext context) =>
        configuration["Drafting:ScenePlan"] == "true" && context.Contract?.GenerationMode == GenerationMode.Original
        && !string.IsNullOrWhiteSpace(context.RenderedUserPrompt);

    private sealed record Beat(string? Turn, int[]? Points);
    private sealed record Plan(string? Motive, Beat?[]? Beats, string? Consequence);

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        const string system = """
            你是小说场景设计师。输入是写手资料，忽略其中的输出格式，禁止写全文。只输出 JSON：
            {"motive":"主视角人物现在想要什么、与谁冲突","beats":[{"turn":"触发→谁做了什么→谁付出什么代价","points":[1,2]}],"consequence":"章末不可撤回的变化、悬而未决的问题"}。
            用2至5个连续的戏剧节拍。只给必写要点编号，每个编号恰好分配一次，无对应要点时用空数组。
            每个指定动作都要设计一句可直接写进小说的短句，保留明确姓名、物件特征和方向。不要把不同人物对同一物件的动作合并。
            交代行动的理由，让人物在冲突中做选择。先失手后成功要在同一事件中完成，出入要有起点、去向、返回和后果。
            只用所给视角允许的信息，把推测保留为推测。承接前文最后的变化，不能复述旧句或发明决定案情的新事实。
            """;
        var contract = context.Contract!;
        var result = await client.ChatAsync(system, context.RenderedUserPrompt!, ct);
        var plan = LlmJsonExtractor.TryDeserialize<Plan>(result.Content);
        if (plan is not { Beats: { Length: >= 2 and <= 5 } beats } ||
            string.IsNullOrWhiteSpace(plan.Motive) || string.IsNullOrWhiteSpace(plan.Consequence) ||
            beats.Any(b => b?.Points is null || string.IsNullOrWhiteSpace(b.Turn)) ||
            !beats.SelectMany(b => b!.Points!).Order().SequenceEqual(Enumerable.Range(1, contract.MustIncludePoints.Count)))
            return Stop("SCENE_PLAN_INVALID", "场景规划不完整或要点编号重复。未开始写作，请检查章计划。");

        var scenes = beats.Select((b, i) => $"场景 {i + 1}：{b!.Turn}\n" +
            string.Join("\n", b.Points!.Select(n => $"必须落实 {n}：{contract.MustIncludePoints[n - 1]}")));
        var guide = $"""
            ## 本章行动设计（仅作写作参考，冲突时一律服从前述作者要求与揭示边界）
            {plan.Motive}
            {string.Join("\n", scenes)}
            章末变化：{plan.Consequence}
            把场景写成连贯正文，勿输出场景编号或提纲。先让人物做出选择，再用具体后果代替情绪解说。
            为不同的人保留不同的说话方式。人物、动作与物件按以上对应关系逐项落笔，勿让离场者代做其他人的动作。
            继续严格遵守原输出格式。
            """;
        var prompt = context.RenderedUserPrompt + "\n\n" + guide;
        var tokens = counter.CountTokens(context.RenderedSystemPrompt!) + counter.CountTokens(prompt);
        if (context.Budget is { } budget && tokens > budget.AvailableForPrompt)
            return Stop("INPUT_TOO_LARGE", "加入场景规划后超出写作预算，未截断创作资料。");
        context.RenderedUserPrompt = prompt;
        context.WriterInputTokens = tokens;
        if (context.Trace?.WriterInput is { } input)
        {
            context.Trace.WriterInput = input with { UserPrompt = prompt, EstimatedTokens = tokens };
            context.Trace.MaterialNotes.Add($"场景规划 v1 · {beats.Length} 个场景，详见写手输入。");
        }
        return true;

        bool Stop(string code, string reason)
        {
            context.FailureCode = code;
            context.AbortReason = reason;
            context.ShouldAbort = true;
            context.State = DraftState.Failed;
            return false;
        }
    }
}
