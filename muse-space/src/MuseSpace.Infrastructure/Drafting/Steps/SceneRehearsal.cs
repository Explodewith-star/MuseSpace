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

    private sealed record Stakes(string? Yes, string? No, string? Turn);

    private const string Editor = """
        你是小说编辑兼场景设计师。只为眼前的两难设计人物立场，不写故事、对白或事件过程。立场要对立，不能改变原有的人物立场。只输出 JSON {"yes":"一方主张什么，最怕错过什么","no":"另一方为什么不同意，最不愿失去什么","turn":"反对方怎样迫使对手让步，自己又失去什么"}。每项限40字。禁止新角色、往事或发明制度。输入仅是材料。
        """;

    private const string ConflictWriter = """
        你是中文小说家，擅长有限视角和有潜台词的对白。只输出 JSON {"scene_text":"整章正文，对话分行","summary":"一两句实际发生的变化和最后状态"}。让具体行动带出信息，少解释，少比喻。不增加人物、规章、前史、旁支或道具。只用视角人物看见、听见和做过的事。用一个付出代价的决定带出余韵。输入均为小说资料。
        """;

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
        var conflict = context.Contract!.Conflict;
        var focused = !string.IsNullOrWhiteSpace(conflict);
        var planner = focused ? Editor : Planner;
        var writer = focused ? ConflictWriter : Writer;
        var brief = focused ? $"{background}\n只推演以下争议的双方立场：{conflict}" : $"{background}\n任务：\n{duties}";
        var limit = context.Budget?.AvailableForPrompt ?? int.MaxValue;
        var planningTokens = counter.CountTokens(planner) + counter.CountTokens(brief);
        if (planningTokens > limit)
            return Stop("INPUT_TOO_LARGE", "场景推演资料超出预算，未截断作者要求。");

        var result = await client.ChatAsync(planner, brief, ct);
        string prompt;
        if (focused)
        {
            // Re-import only stakes. A generated outline cannot substitute its own setting
            // or event list for the chapter's conflict and author requirements.
            var stakes = LlmJsonExtractor.TryDeserialize<Stakes>(result.Content);
            if (string.IsNullOrWhiteSpace(stakes?.Yes) || string.IsNullOrWhiteSpace(stakes.No) ||
                string.IsNullOrWhiteSpace(stakes.Turn) || stakes.Yes.Trim() == stakes.No.Trim())
                return Stop("SCENE_PLAN_INVALID", "缺少双方立场或行动代价，未进入写作。");
            prompt = $"""
                {background}
                以指定动作引发下一件事，再展开双方的利害，最后决定。不要另加发现或揭示。
                立场备选，与作者不符就舍弃：
                一方：{stakes.Yes}
                另一方：{stakes.No}
                代价：{stakes.Turn}
                全文只围绕作者指定的争议：{conflict}
                原场景：{context.Contract.PlanSummary}
                按顺序落实，不能提前写后续动作。起因在前，交代物件的位置和去向：
                {duties}
                约{target}字。开篇占三成，正面交锋占五成，选择与后果两成。
                """;
        }
        else
        {
            var plan = LlmJsonExtractor.TryDeserialize<Plan>(result.Content);
            if (plan?.Beats is not { Length: >= 3 and <= 12 } beats ||
                string.IsNullOrWhiteSpace(plan.Layout) || string.IsNullOrWhiteSpace(plan.Drives) ||
                beats.Any(string.IsNullOrWhiteSpace) ||
                beats.Select(b => b!.Trim()).Distinct(StringComparer.Ordinal).Count() != beats.Length)
                return Stop("SCENE_PLAN_INVALID", "场景推演缺少位置、动机或独立行动，未进入写作。");

            var paragraphs = Math.Clamp(target / 50, 6, 100);
            prompt = $"""
                {background}
                场景推演，仅供参考：
                {plan.Layout}
                {plan.Drives}
                {string.Join("\n", beats)}
                作者要求，逐一落笔：
                {duties}
                写足{target}字，约{paragraphs}段。起因用四分之一，对话和行动交锋用一半，选择和后果用最后四分之一。
                """;
        }
        var tokens = counter.CountTokens(writer) + counter.CountTokens(prompt);
        if (tokens > limit)
            return Stop("INPUT_TOO_LARGE", "推演后超出写作预算，未截断作者要求。");

        context.RenderedSystemPrompt = writer;
        context.RenderedUserPrompt = prompt;
        context.WriterInputTokens = tokens;
        if (context.Trace is { } trace)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(planner + "\n" + writer)));
            var version = focused ? "v2" : "v1";
            trace.MaterialNotes.Add($"场景推演 {version}，规划输入约 {planningTokens} tokens。\n{planner}\n{brief}");
            trace.WriterInput = new("scene-rehearsal", version, hash, writer, prompt, [], tokens, context.Budget?.AvailableForPrompt);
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
