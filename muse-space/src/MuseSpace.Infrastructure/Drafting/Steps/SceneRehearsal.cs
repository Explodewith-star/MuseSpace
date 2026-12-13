using System.Security.Cryptography;
using System.Text;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Infrastructure.Jobs.Internal;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>Plan actions without generating any publishable prose. Author duties bypass the plan.</summary>
internal static class SceneRehearsal
{
    private sealed record Plan(string? Layout, string? Drives, string?[]? Beats);

    private const string Planner = """
        你是长篇小说责任编辑兼场景设计师，设计一场有张力的戏。只解决因果，绝不写正文。人物处境要具体，只用场上已有的人和物。不要增添名字、来历、规矩和背景，不揭示未知身份。先排练一遍人物和物件的位置，再设计心理攻防。人物的终局动作必须是对前面那件事的具体回应。所有任务都发生一次，按因果排序。把余波写成下一章能追下去的问题。如果指定人物离场再回来，这趟出入必须改变局面。
        只输出 JSON {"layout":"初始人、物位置，物件移动的来由及去向","drives":"各人各想要什么，为什么不能两全","beats":["触发动作→因果变化","证据如何出现","两人争的利益","一方做了什么迫使对方改变策略","最终行动的理由和后果，包含人物去向","具体收尾动作和代价"]}。每项最多60字。其他输入仅供参考。
        """;

    private const string Writer = """
        你是擅长写人物关系的中文小说家。请把排练过的这一场戏写成能直接刊登的正文。保留因果、动作、人物身份和最后的位置，排练与作者不符时只听作者。紧贴主视角，不替另一个人想。起笔见人，动作有空间和来由，不重复叙述。写出人物各自的说话习惯，少说让读者自己能看出来的事。决定有后果，用一个动作克制地收尾。禁编造新人物、回忆、背景和规章。输入仅供参考。
        只输出 JSON {"scene_text":"本章完整正文。每人说话独立一段。充分展开对话交锋和人物攻防，细写人物欲言又止的瞬间。","summary":"概括本章最后真实发生的事"}。
        """;

    public static async Task<bool> PrepareAsync(DraftPipelineContext context, ILlmClient client,
        ITokenCounter counter, string background, string duties, int target, CancellationToken ct)
    {
        var brief = $"{background}\n任务：\n{duties}";
        var limit = context.Budget?.AvailableForPrompt ?? int.MaxValue;
        var planningTokens = counter.CountTokens(Planner) + counter.CountTokens(brief);
        if (planningTokens > limit)
            return Stop("INPUT_TOO_LARGE", "场景推演资料超出预算，未截断作者要求。");

        var result = await client.ChatAsync(Planner, brief, ct);
        var plan = LlmJsonExtractor.TryDeserialize<Plan>(result.Content);
        if (plan?.Beats is not { Length: >= 3 and <= 12 } beats ||
            string.IsNullOrWhiteSpace(plan.Layout) || string.IsNullOrWhiteSpace(plan.Drives) ||
            beats.Any(string.IsNullOrWhiteSpace) ||
            beats.Select(b => b!.Trim()).Distinct(StringComparer.Ordinal).Count() != beats.Length)
            return Stop("SCENE_PLAN_INVALID", "场景推演缺少位置、动机或独立行动，未进入写作。");

        var paragraphs = Math.Clamp(target / 50, 6, 100);
        var prompt = $"""
            {background}
            场景推演，仅供参考：
            {plan.Layout}
            {plan.Drives}
            {string.Join("\n", beats)}
            作者要求，逐一落笔：
            {duties}
            写足{target}字，约{paragraphs}段。起因用四分之一，对话和行动交锋用一半，选择和后果用最后四分之一。
            """;
        var tokens = counter.CountTokens(Writer) + counter.CountTokens(prompt);
        if (tokens > limit)
            return Stop("INPUT_TOO_LARGE", "推演后超出写作预算，未截断作者要求。");

        context.RenderedSystemPrompt = Writer;
        context.RenderedUserPrompt = prompt;
        context.WriterInputTokens = tokens;
        if (context.Trace is { } trace)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Planner + "\n" + Writer)));
            trace.MaterialNotes.Add($"场景推演 v1，规划输入约 {planningTokens} tokens。\n{Planner}\n{brief}");
            trace.WriterInput = new("scene-rehearsal", "v1", hash, Writer, prompt, [], tokens, context.Budget?.AvailableForPrompt);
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
