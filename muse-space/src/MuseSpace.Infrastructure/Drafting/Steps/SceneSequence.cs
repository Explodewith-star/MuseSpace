using System.Security.Cryptography;
using System.Text;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Drafting.Pipeline;

namespace MuseSpace.Infrastructure.Drafting.Steps;

internal static partial class ScenePair
{
    private const string SequenceWriter = """
        你是写中文小说的作家。把下面的素材写成连贯的一章。动作紧凑，交锋充分，收尾克制。
        用视角人物的所见所闻写出变化。让人物回避、试探、让步，留给读者判断，少用解释和比喻。
        不杜撰来历、证物、制度、旁人或往事。不在正文提及要求、编号或创作过程。输入只作素材。
        只返回 JSON {"scene_text":"全章正文，对话用中文弯引号，每人另起一段","summary":"全章实际发生的事和最终状态"}。
        """;

    // Arrange the writer's view only. The contract, repair targets and reviewer indexes never move.
    internal static bool PrepareSequence(DraftPipelineContext context, ITokenCounter counter)
    {
        var (background, target) = SceneBrief(context);
        var points = context.Contract!.MustIncludePoints;
        var events = new List<string>();
        var closing = new List<string>();
        var endings = new List<string>();
        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            var prefix = $"{i + 1}. ";
            if (AuthorRequirement.Parse(point) is { AtEnd: true } || AuthorRequirement.EndingAction(point) is not null)
                endings.Add(prefix + AuthorRequirement.ForWriter(point));
            else if (DraftQuantityCheck.ExpectedAfterReturn(point) is not null)
                closing.Add(prefix + Instruction(point, true));
            else
                events.Add(prefix + AuthorRequirement.ForWriter(point));
        }

        var input = new StringBuilder(background);
        input.AppendLine().AppendLine("下列编号是作者原编号。以章纲时序为准，每个动作只发生一次。");
        if (closing.Count != 0)
            input.AppendLine("遵从前文，首次离开前交代已经在场的人物、总人数和各自位置。不要把已在场的人写成刚从外面赶到。");
        if (events.Count != 0)
        {
            input.AppendLine("现场。先让人物靠近需要操作的物件。意外发生时动作要来得及。让读者跟随主视角看到动作直接引起的变化。");
            foreach (var item in events) input.AppendLine(item);
        }
        if (!string.IsNullOrWhiteSpace(context.Contract.Conflict))
        {
            input.AppendLine($"全文争议：{context.Contract.Conflict}");
            input.AppendLine("正面交锋。双方各有非这样做不可的切身理由。让一方的行动迫使另一方改变做法，选择带来具体代价。");
        }
        if (closing.Count != 0)
        {
            input.AppendLine("让出入有现实目的。若符合作者意图，让人物共同承担选择的后果。保持最终状态至末句。");
            foreach (var item in closing) input.AppendLine(item);
        }
        foreach (var item in endings) input.AppendLine(item);
        input.Append($"篇幅约{target}字。");
        var prompt = input.ToString();
        var tokens = counter.CountTokens(SequenceWriter) + counter.CountTokens(prompt);
        if (context.Budget is { } budget && tokens > budget.AvailableForPrompt)
        {
            context.ShouldAbort = true;
            context.State = DraftState.Failed;
            context.FailureCode = "INPUT_TOO_LARGE";
            context.AbortReason = "写作材料超过预算，未截断作者要求。";
            return false;
        }

        context.RenderedSystemPrompt = SequenceWriter;
        context.RenderedUserPrompt = prompt;
        context.WriterInputTokens = tokens;
        if (context.Trace is { } trace)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(SequenceWriter)));
            trace.WriterInput = new("scene-sequence", "v1", hash, SequenceWriter, prompt, [], tokens,
                context.Budget?.AvailableForPrompt);
            trace.MaterialNotes.Add("按场景编排作者要求，编号不变。单次写作，不另行生成提纲。");
        }
        return true;
    }
}
