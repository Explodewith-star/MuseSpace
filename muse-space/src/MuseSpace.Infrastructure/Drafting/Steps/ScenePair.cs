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
        你是小说场景设计师兼作家。只写前半场，先设计人物位置和各自盘算，再写连续正文。只输出 JSON {"blocking":"人和物的位置，怎样由一个动作引发下一个","motive":"双方的矛盾","price":"主角的两难","scene_text":"前半场正文"}。动作有因果，瞬间的事在一句内完成，之前布置好位置。伏笔从现场取材，不增添人物、往事和规定。对白另起一段。止于压力最大处，不做决定。输入均为素材。
        """;

    private const string Last = """
        你是中文小说家。接上最后一句，只写余下场景。通过行动完成余下事件，把决定权交给视角人物，让读者从最后的动作看出代价。人物只凭亲历的事作判断，不武断推理。物件要移动，先写谁动了它。不添加人物、往事和规章。避免复述、排比和解释性尾声。对白另起一段。输入均为素材。只输出 JSON {"scene_text":"后半场正文","summary":"全章变化及最后状态"}。
        """;

    [GeneratedRegex(@"^(?<who>[\p{IsCJKUnifiedIdeographs}]{1,4})走出(?<place>[\p{IsCJKUnifiedIdeographs}]{1,8})后返回[，,](?:最后|最终)(?<state>.+)$")]
    private static partial Regex SimpleReturn();

    [GeneratedRegex(@"(?<![^，,。；;：:\s])(?:约|全章约?|目标)?([1-9][0-9]{2,3})\s*字(?=[，,。；;！\s]|$)")]
    private static partial Regex LengthHint();

    private static string Instruction(string point, bool rehearse = false)
    {
        if (AuthorRequirement.RequiredAlias(point) is { } alias)
            return rehearse ? $"{point}（开篇即由他人喊出“{alias}”，本人回应，叙述用本名）"
                : $"{point}（叙述用本名，别人以“{alias}”称呼，本人回应）";
        if (AuthorRequirement.IsOpening(point))
            return $"{point}（在急促动作开始之前用“{point.TrimEnd('。', '！')}”起句，让动作引发变化）";
        if (AuthorRequirement.RetryVerb(point) == "接住")
        {
            var halves = point.Split(['，', ',', '；', '。'], 2);
            var at = halves[0].IndexOf("第一次", StringComparison.Ordinal);
            if (at > 0 && halves.Length == 2)
                return $"{point}（这两次动作发生在空中同一瞬间，不要先写落地。写成“{halves[0]}，……{halves[0][..at]}{halves[1]}”中间只写下落细节）";
        }
        if (DraftQuantityCheck.ExpectedAfterReturn(point) is { } count)
        {
            var match = SimpleReturn().Match(point.Trim());
            if (!match.Success)
                return $"{point}（分别写明离开和返回的理由、姓名和实际动作。回来后另起一句写清场内仍有{count}人，之后不再改变人数）";
            var who = match.Groups["who"].Value;
            var place = match.Groups["place"].Value;
            var state = match.Groups["state"].Value;
            if (!rehearse)
                return $"{point}（临近章末分段写“{who}走出{place}”和“{who}返回{place}”，让出入有来由、有时间经过，影响人物选择。返回后另起一句交代“{state}”。此后人数不变）";
            return $"{point}（收尾时写“{who}走出{place}”，临近章末才写“{who}返回{place}”。让出入有来由、有时间经过，影响人物选择。最末段另起一句交代“{state}”。此后人数不变）";
        }
        return AuthorRequirement.ForWriter(point);
    }

    internal static string? WriterBoundary(DraftPipelineContext context)
    {
        var original = context.Contract!.BoundaryInstruction;
        if (!context.PromptVariables.TryGetValue("chapter_boundary", out var compiled) || string.IsNullOrWhiteSpace(compiled))
            return original;
        return string.IsNullOrWhiteSpace(original) || compiled.Contains(original, StringComparison.Ordinal)
            ? compiled : $"{original}\n{compiled}";
    }

    private static (string Background, int Target) SceneBrief(DraftPipelineContext context)
    {
        var contract = context.Contract!;
        var goal = contract.SceneGoal ?? "";
        var length = LengthHint().Match(goal);
        var target = length.Success ? int.Parse(length.Groups[1].Value) : 2000;
        if (length.Success)
        {
            var prefix = goal[..length.Index];
            var suffix = goal[(length.Index + length.Length)..];
            if (suffix.Length == 0 || "，,。；;！".Contains(suffix[0]))
                prefix = prefix.TrimEnd('，', ',');
            goal = prefix.Length == 0 ? suffix.TrimStart('，', '。', ',') : prefix + suffix;
        }
        var background = $"""
            {context.RepairContext}
            章纲：{contract.PlanSummary}
            目标：{goal}
            冲突：{contract.Conflict}
            情绪：{contract.EmotionCurve}
            边界：{WriterBoundary(context)}
            """;
        return (background, target);
    }

    public static async Task<bool> PrepareAsync(DraftPipelineContext context, ILlmClient client, ITokenCounter counter, CancellationToken ct, bool rehearse = false)
    {
        var contract = context.Contract!;
        var (background, target) = SceneBrief(context);
        var points = contract.MustIncludePoints;
        if (rehearse)
        {
            var tasks = points.OrderBy(p => AuthorRequirement.Parse(p)?.AtEnd == true ? 2 :
                DraftQuantityCheck.ExpectedAfterReturn(p) is null ? 0 : 1).Select(p => Instruction(p, true));
            var duties = string.Join("\n", tasks);
            if (points.Any(p => DraftQuantityCheck.ExpectedAfterReturn(p) is not null))
                duties = "第一段在叙述中点明地点和已经在场的总人数，用中文数字。\n" + duties;
            return await SceneRehearsal.PrepareAsync(context, client, counter, background, duties, target, ct);
        }
        var split = (points.Count + 1) / 2;
        var hasReturn = points.Any(p => DraftQuantityCheck.ExpectedAfterReturn(p) is not null);
        var opening = new List<string>();
        var ending = new List<string>();
        var facts = new List<string>();
        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            // Keep each requirement intact. A return with a final balance already supplies
            // the second scene. Otherwise reserve the second half of the author's sequence.
            var late = AuthorRequirement.Parse(point)?.AtEnd == true ||
                (hasReturn ? DraftQuantityCheck.ExpectedAfterReturn(point) is not null : i >= split);
            if (!late && AuthorRequirement.Parse(point) is null) facts.Add(point);
            (late ? ending : opening).Add($"{i + 1}. {Instruction(point)}");
        }
        if (hasReturn)
            opening.Insert(0, "第一段在叙述中写明地点、人数与各自的位置。暂不安排出入，留到后半场。");
        var brief = $"""
            {background}
            请把下列动作紧凑写在同一场戏，务必完整。
            {string.Join("\n", opening)}
            约{target * 2 / 5}字。写到冲突最强处，保留选择和后果。
            """;
        var limit = context.Budget?.AvailableForPrompt ?? int.MaxValue;
        var firstTokens = counter.CountTokens(First) + counter.CountTokens(brief);
        if (firstTokens > limit) return Stop("INPUT_TOO_LARGE", "前场资料超出预算。");
        var result = await client.WriteDraftAsync(First, brief, ct);
        if (result.WriterStreamReceipt is { } wire)
        {
            if (context.Trace is not { } writerTrace || context.TaskId is not Guid task || context.SaveTraceAsync is not { } persist)
                return Stop(ChapterDraftTracker.UnconfirmedReceipt, "前场写手回执暂无法绑定原任务。");
            writerTrace.OpeningWriterReceipt = new(task, context.RequestId, wire.ResponseId, wire.ObservedAt,
                wire.Complete, wire.UsageRecorded, result.InputTokens, result.OutputTokens);
            if (wire.Complete) writerTrace.OriginalOpeningReply = result.Content;
            await persist(ct);
            if (!wire.Complete)
                return Stop(ChapterDraftTracker.UnconfirmedReceipt, "前场写手回执不完整，原任务待核。");
        }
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
            已发生的动作不再重复。以正文中的位置和状态为准，保持信息边界。
            前场须维持的事实：{string.Join("；", facts)}
            下半场约{Math.Max(target / 5, target - prose.Length)}字。写选择及其后果。落实余下要求，若无则不要另加事件。
            {string.Join("\n", ending)}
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
            trace.MaterialNotes.Add($"分场写作 v3，前场 {prose.Length} 字。前场输入约 {firstTokens} tokens。以下写手输入是后场实际请求。");
            trace.MaterialNotes.Add($"前场请求\n{First}\n{brief}");
            trace.WriterInput = new("scene-pair", "v3", hash, Last, continuation, [], tokens, context.Budget?.AvailableForPrompt);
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
