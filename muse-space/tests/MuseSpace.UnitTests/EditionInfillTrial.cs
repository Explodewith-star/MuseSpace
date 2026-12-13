using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

// Synthetic controls only. The caller provides the responses, never a credential.
internal static class EditionInfillTrial
{
    internal sealed record Story(SceneTrialSource Source, SceneDesign Design, SectionQuestion[] Questions);
    internal static Story Split(string json)
    {
        var book = JsonSerializer.Deserialize<Story>(json, new JsonSerializerOptions
            { Converters = { new JsonStringEnumConverter() } })!;
        var source = book.Source;
        var actions = source.Contract.Actions;
        var take = actions[0] with { Id = "take" };
        var contract = source.Contract with
        {
            Actions = [take, actions[0] with { After = ["take"] }, .. actions.Skip(1)]
        };
        var instructions = source.Instructions.ToDictionary();
        instructions["take"] = new("从文件夹里抽出两张封样。");
        instructions["raise"] = new("把两张封样一左一右摆在桌上。");
        var beats = book.Design.Beats;
        var design = book.Design with { Beats = [beats[0] with { Actions = ["take", "raise"] }, .. beats.Skip(1)] };
        var q = book.Questions;
        q[1] = q[1] with { Probe = new("送印的截止时间落在哪一天的晚上？包括标到几点前的写法。",
            ["当天晚上", "次日晚上", "其他时间", "未交代"], "当天晚上") };
        q[4] = new(ReaderRule.Action, "宋遥从文件夹里抽出两张封样。",
            new("摆放之前，有没有写宋遥从文件夹中取出两张封样的动作？",
                ["写出取出动作", "没写取出动作", "由别人取出"], "写出取出动作"));
        SectionQuestion placed = new(ReaderRule.Action, "宋遥把两张封样一左一右摆在桌上。",
            new("正文里谁实际把两张封样摆在桌上？",
                ["宋遥亲手摆好", "陈墨亲手摆好", "没写摆放动作"], "宋遥亲手摆好"));
        return new(source with { Contract = contract, Instructions = instructions }, design, [.. q, placed]);
    }

    internal static Story SeparateFacts(Story book)
    {
        var q = book.Questions.ToArray();
        q[2] = q[2] with
        {
            Probe = new("拍摄照片版的是谁？", ["宋遥", "陈墨", "未交代或其他"], "宋遥"),
            Additional = [
                new("画速写版的是谁？", ["宋遥", "陈墨", "未交代或其他"], "陈墨"),
                new("本期能采用几张封面？", ["只能留一张", "两张都能用", "没有明确数量"], "只能留一张")
            ]
        };
        return book with { Questions = q };
    }

    internal static readonly SectionChoice Choice = new("settle", "校刊封面", "照片版", "速写版");

    internal static ImmutableArray<ReaderGoal> Goals(Story book)
    {
        var goals = book.Questions.Select((q, i) =>
            new ReaderGoal($"g{i}", q.Rule, q.Description, i == 5 ? "g4" : null));
        var pending = Choice.Before(new("宋遥", book.Source.Instructions["settle"].Text,
            4, new("settle", Decision: book.Design.Fork.First.Decision)));
        return new SectionQuestions("take", [.. book.Questions]).Bind([.. goals], pending);
    }

    internal static ImmutableArray<ApprovedAddition> Sites(string prose, EvidenceVersion version)
    {
        var lines = SceneProbe.Sentences(prose).ToArray();
        Citation At(SceneProbe.Sentence s) => new(version, s.Paragraph, s.Text);
        return [new("g4", At(lines[0]), true), new("g0", At(lines[1]), false), new("g3", At(lines[^1]), false)];
    }

    internal static Task<SceneTrialResult> ContinueAsync(Story book, string preview,
        Func<string, string, CancellationToken, Task<string>> ask, bool requireEvidence = false,
        Action<SectionResult>? observe = null)
    {
        var revision = SceneChoice.Revision(book.Source, book.Design);
        return SceneTrial.RunBoundAsync(book.Source, book.Design,
            [new(revision, book.Design.Fork.Question, "drawing", DesignStatus.Confirmed)],
            (_, _) => Task.FromResult<ScenePlanReview?>(new ScenePlanReview(PlanFinding.Supported,
                PlanFinding.Supported, PlanFinding.Supported, "固定试验已核对原分支")),
            async (input, ct) =>
            {
                int section = 0;
                var lines = input.Brief.Split('\n');
                var run = await SceneSections.WriteAsync(input, SceneDisclosureLayout.Revision(input),
                    [new(lines[0], "take"), new(lines[1], "take"), new(lines[2], "take"),
                     new(lines[3], "take"), new(lines[4], "front")], 700, 1000,
                    (s,u,t) => ++section == 1 ? Task.FromResult(preview) : ask(s,u,t), ask, ct,
                    choice: Choice with { RequireDecisionEvidence = requireEvidence }, questions: new("take", [.. book.Questions]));
                observe?.Invoke(run);
                return run.Text ?? "";
            });
    }

    // A separate diagnostic, never used to override a failed third section.
    internal static ImmutableArray<ReaderGoal> EndingQuestions => [
        new("left", ReaderRule.Action, "宋遥说出左图的刊名效果。", Probe:
            new("宋遥向陈墨说左图的刊名看起来如何？", ["模糊", "清楚", "没有说"], "模糊")),
        new("right", ReaderRule.Action, "宋遥说出右图的刊名效果。", Probe:
            new("宋遥向陈墨说右图的刊名看起来如何？", ["模糊", "清楚", "没有说"], "清楚")),
        new("choice", ReaderRule.Action, "宋遥说出选陈墨的版本。", "right",
            new("宋遥开口选了谁的版本？", ["自己的", "陈墨的", "没有说定"], "陈墨的")),
        new("clip", ReaderRule.Action, "陈墨把封样夹在送印单上。", "choice",
            new("陈墨最后怎样处理封样和送印单？", ["已夹在一起", "只放置或对齐", "别人夹的", "未写或其他"], "已夹在一起")),
        new("sign", ReaderRule.Action, "宋遥签名。", "clip",
            new("送印单最后由谁签名？", ["宋遥", "陈墨", "未写或其他"], "宋遥"))
    ];

    internal static string EndingControl(string original, string actor) =>
        original.Replace("陈墨把封样端端正正地放到送印单上方，纸页一角对齐，像是怕多出一点。",
            $"{actor}把速写封样和送印单对齐，用一枚回形针把两张纸夹在一起。");
}
