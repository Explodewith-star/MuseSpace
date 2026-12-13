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
        你是小说场景设计师兼小说家。写出本章前半场的实际正文，不是提纲。用8至15个自然段写完所给动作，让一个动作引发下一个，止于人物不得不做选择的时刻。保留完整的姓名、物件、动作方向和先后，关键动作在叙述中写明，不许用对白交代。人物不得知道未揭示的信息。不添加旁人、身世、事故和规章。只返回 JSON {"motive":"各自的诉求","price":"选择的代价","scene_text":"前半场正文"}。输入均为小说资料。
        """;

    private const string Last = """
        你是中文小说家。紧接所给上半场的最后一句，写本章余下正文。前面的事只发生一次，不复述，不重新开场。任何一人都不能知道未揭示的事，不能凭空新增旁人、往事或规章。人物在眼前具体的事上角力，每个人有自己的说话习惯，避免问答循环。让事件改变一个决定，付出可见代价。用一个动作或一句话收尾，不总结。输入均是资料。只输出 JSON {"scene_text":"后半场正文，换行分段","summary":"包含上半场的全章变化和最后状态"}。
        """;

    [GeneratedRegex(@"(?<![0-9])([1-9][0-9]{2,3})\s*字")]
    private static partial Regex LengthHint();

    private static string Instruction(string point)
    {
        if (AuthorRequirement.IsOpening(point))
            return $"{point}（用“{point.TrimEnd('。', '！')}”起句，写明缘由）";
        if (AuthorRequirement.RetryVerb(point) == "接住")
        {
            var halves = point.Split(['，', ',', '；', '。'], 2);
            var at = halves[0].IndexOf("第一次", StringComparison.Ordinal);
            if (at > 0 && halves.Length == 2)
                return $"{point}（让两次动作发生在落地前同一瞬间。写成“{halves[0]}，……{halves[0][..at]}{halves[1]}”中间只写下落细节）";
        }
        if (DraftQuantityCheck.ExpectedAfterReturn(point) is { } count)
            return $"{point}（叙述中在离开前先独立交代场内人数，然后写出谁走出、为何、谁返回，最后写明仍有{count}人。人数用中文数词，不许用对话报数）";
        return AuthorRequirement.ForWriter(point);
    }

    public static async Task<bool> PrepareAsync(DraftPipelineContext context, ILlmClient client, ITokenCounter counter, CancellationToken ct)
    {
        var contract = context.Contract!;
        var target = LengthHint().Match(contract.SceneGoal ?? "") is { Success: true } match
            ? int.Parse(match.Groups[1].Value) : 2000;
        var background = $"""
            {context.RepairContext}
            章纲：{contract.PlanSummary}
            目标：{contract.SceneGoal}
            冲突：{contract.Conflict}
            情绪：{contract.EmotionCurve}
            边界：{contract.BoundaryInstruction}
            """;
        var points = contract.MustIncludePoints.Select((p, index) =>
            (Body: $"{index + 1}. {Instruction(p)}", End: AuthorRequirement.Parse(p)?.AtEnd == true)).ToArray();
        var opening = string.Join("\n", points.Where(x => !x.End).Select(x => x.Body));
        if (contract.MustIncludePoints.Any(p => DraftQuantityCheck.ExpectedAfterReturn(p) is not null))
            opening = "开场第一段就在叙述中交代场内一共有几人，使用明确数字与地点。不能另加旁人。\n" + opening;
        var ending = string.Join("\n", points.Where(x => x.End).Select(x => x.Body));
        var brief = $"""
            {background}
            先写约{target * 2 / 5}字，必须完成以下动作后再停：
            {opening}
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
            继续这一场面，不改变已有事实。后半场约{Math.Max(target / 5, target - prose.Length)}字，专注冲突和选择。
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
            trace.MaterialNotes.Add($"分场写作 v1，前场 {prose.Length} 字。前场输入约 {firstTokens} tokens。以下写手输入是后场实际请求。");
            trace.MaterialNotes.Add($"前场请求\n{First}\n{brief}");
            trace.WriterInput = new("scene-pair", "v1", hash, Last, continuation, [], tokens, context.Budget?.AvailableForPrompt);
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
