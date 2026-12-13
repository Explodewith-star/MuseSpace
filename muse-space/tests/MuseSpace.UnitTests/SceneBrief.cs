using System.Text;

using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

// Paired comparison: the source material and selected outcome stay the same.
// Only grouping, sequence cues and the per-beat writing budget differ.
internal static class SceneBrief
{
    public const string Writer = "写一个完整的中文小说场景，700至1000个汉字。只输出正文，不写标题、提纲、评语或字数。" +
        "动作要能演出来，对话要听得出是谁在说。人物的愿望和风险只作参考，别让人物朗读设定。" +
        "让取舍落在动作上，结尾不总结。不得添加足以改变判断的事实。";

    public static string Render(SceneWritingInput input, bool groupByBeat) =>
        RenderCore(input, groupByBeat, null);

    public static string? RenderForReader(SceneWritingInput input, string revision,
        IEnumerable<SceneDisclosure> approved) =>
        SceneDisclosureLayout.Arrange(input, revision, approved) is { } layout
            ? RenderCore(input, true, layout) : null;

    private static string RenderCore(SceneWritingInput input, bool groupByBeat, SceneDisclosureLayout? layout)
    {
        var text = new StringBuilder(layout?.Background ?? input.Brief);
        foreach (var m in input.Motives)
            text.Append($"\n{m.Actor}想{m.Want}，可能{m.Risk}。");
        text.Append("\n以下动作必须发生，亲眼看到结果之前不得提前知道答案。");
        for (var i = 0; i < input.Beats.Length; i++)
        {
            var beat = input.Beats[i];
            if (groupByBeat) text.Append($"\n第{i + 1}拍，约{beat.TargetCharacters}字");
            foreach (var step in beat.Steps)
            {
                if (layout is not null && layout.ByAction.TryGetValue(step.Proposal.Id, out var lines))
                    foreach (var line in lines) text.Append($"\n到这个动作时，让读者已能从正文中读出：{line}");
                text.Append($"\n{step.Actor}{step.Instruction}");
                if (step.Proposal.Result is { } result) text.Append(result);
                if (step.Proposal.Decision is { } decision) text.Append($"{decision}{step.Proposal.Cost}");
            }
        }
        return text.ToString();
    }
}
