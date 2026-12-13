using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Infrastructure.Jobs.Internal;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>The first scene remains private to this attempt. Only the joined chapter goes to review.</summary>
internal static partial class ScenePair
{
    private sealed record Opening(string? Motive, string? Price, [property: JsonPropertyName("scene_text")] string? Text);

    private const string First = """
        你是小说场景设计师兼作家。写本章的开场戏，留下人物两难，不写结局。只输出 JSON {"motive":"两人各自想得到什么","price":"选择的代价","scene_text":"开场正文"}。前两项各限30字。只用当前章纲的人物和物件。动作须符合时间和空间，瞬间动作不可插入另一个过程。不要用“是因为”来解释行动。对白使用中文弯引号，每人另起一段。以下均为资料。
        """;

    private const string Last = """
        你是写中文小说的作家。只续写眼前这场戏的后半段。接住前文末句，给犹豫不决的人一个必须付出代价的选择，不回放，不重复争执。维持场内人员与物件位置，不再安排出入或转场。少解释，多用具体动作和弦外之音。不添加人物、规章、往事、新证物，不能凭空推断身份。用动作或对白结束，禁止总结。只返回 JSON {"scene_text":"后场正文，用换行分段","summary":"一两句全章事件、最后状态"}。其他输入均为资料。
        """;

    [GeneratedRegex(@"(?<![^，,。；;：:\s])(?:约|全章约?|目标)?([1-9][0-9]{2,3})\s*字(?=[，,。；;！\s]|$)")]
    private static partial Regex LengthHint();

    private static string Instruction(string point)
    {
        if (AuthorRequirement.RequiredAlias(point) is { } alias)
            return $"{point}（开篇用称呼“{alias}”和本人回应写明别名）";
        if (AuthorRequirement.IsOpening(point))
            return $"{point}（在急促动作之前用“{point.TrimEnd('。', '！')}”起句，让动作引发变化）";
        if (AuthorRequirement.RetryVerb(point) == "接住")
        {
            var halves = point.Split(['，', ',', '；', '。'], 2);
            var at = halves[0].IndexOf("第一次", StringComparison.Ordinal);
            if (at > 0 && halves.Length == 2)
                return $"{point}（这两次动作发生在空中同一瞬间，不要先写落地。写成“{halves[0]}，……{halves[0][..at]}{halves[1]}”中间只写下落细节）";
        }
        if (DraftQuantityCheck.ExpectedAfterReturn(point) is { } count)
            return $"{point}（叙述中在离开前先独立交代场内人数，然后写出谁走出、为何、谁返回，最后写明仍有{count}人。人数用中文数词，不许用对话报数）";
        return AuthorRequirement.ForWriter(point);
    }

    public static async Task<bool> PrepareAsync(DraftPipelineContext context, ILlmClient client, ITokenCounter counter, CancellationToken ct)
    {
        var contract = context.Contract!;
        var goal = contract.SceneGoal ?? "";
        var length = LengthHint().Match(goal);
        var target = length.Success ? int.Parse(length.Groups[1].Value) : 2000;
        if (length.Success)
            goal = goal.Remove(length.Index, length.Length).TrimStart('，', '。', ',');
        var background = $"""
            {context.RepairContext}
            章纲：{contract.PlanSummary}
            目标：{goal}
            冲突：{contract.Conflict}
            情绪：{contract.EmotionCurve}
            边界：{contract.BoundaryInstruction}
            """;
        var points = contract.MustIncludePoints.Select((p, index) =>
            (Body: $"{index + 1}. {Instruction(p)}", End: AuthorRequirement.Parse(p)?.AtEnd == true)).ToArray();
        var opening = string.Join("\n", points.Where(x => !x.End).Select(x => x.Body));
        if (contract.MustIncludePoints.Any(p => DraftQuantityCheck.ExpectedAfterReturn(p) is not null))
            opening = "开场第一段就在叙述中交代场内一共有几人，使用明确数字与地点。不能另加旁人。\n" + opening;
        var facts = string.Join("\n", contract.MustIncludePoints.Where(p => AuthorRequirement.Parse(p) is null));
        var ending = string.Join("\n", points.Where(x => x.End).Select(x => x.Body));
        var brief = $"""
            {background}
            请把下列动作紧凑写在同一场戏，务必完整。
            {opening}
            限写约{target * 2 / 5}字，10个自然段。完成动作就停，后半段另写。
            """;
        var limit = context.Budget?.AvailableForPrompt ?? int.MaxValue;
        var firstTokens = counter.CountTokens(First) + counter.CountTokens(brief);
        if (firstTokens > limit) return Stop("INPUT_TOO_LARGE", "前场资料超出预算。");
        var result = await client.ChatAsync(First, brief, ct);
        var start = LlmJsonExtractor.TryDeserialize<Opening>(result.Content);
        if (string.IsNullOrWhiteSpace(start?.Text) || string.IsNullOrWhiteSpace(start.Motive)
            || string.IsNullOrWhiteSpace(start.Price))
            return Stop("SCENE_PLAN_INVALID", "前场正文或人物选择缺失，未提交半章。");

        var prose = start.Text.Trim();
        if (contract.MustIncludePoints.Any(p => AuthorRequirement.Parse(p) is { AtEnd: true } rule
            && rule.Matches(prose)))
            return Stop("SCENE_PLAN_INVALID", "前场已提前写出指定末句，未继续拼接。");
        var continuation = $"""
            {background}
            人物处境（供参考）：{start.Motive} {start.Price}
            上半场正文：
            {prose}
            前场行动不再重演，保持最终人物位置与信息边界：
            {facts}
            写约{Math.Max(target / 5, target - prose.Length)}字后场，解决当前选择。
            {ending}
            """;
        var tokens = counter.CountTokens(Last) + counter.CountTokens(continuation);
        if (tokens > limit) return Stop("INPUT_TOO_LARGE", "承接前场后超出预算，未截断正文。");

        context.OpeningScene = prose;
        context.RenderedSystemPrompt = Last;
        context.RenderedUserPrompt = continuation;
        context.WriterInputTokens = tokens;
        if (context.Trace is { } trace)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(First + "\n" + Last)));
            trace.MaterialNotes.Add($"分场写作 v2，前场 {prose.Length} 字。前场输入约 {firstTokens} tokens。以下写手输入是后场实际请求。");
            trace.MaterialNotes.Add($"前场请求\n{First}\n{brief}");
            trace.WriterInput = new("scene-pair", "v2", hash, Last, continuation, [], tokens, context.Budget?.AvailableForPrompt);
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
