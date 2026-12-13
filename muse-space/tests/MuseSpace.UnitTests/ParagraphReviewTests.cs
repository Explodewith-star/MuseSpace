using Microsoft.Extensions.Configuration;
using MuseSpace.Domain.Entities;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Infrastructure.Drafting.Steps;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed partial class ChapterDraftValidationTests
{
    private const string TestChapter = "船靠岸了。\r\n\r\n阿远推开木门。\r\n细雨沿着伞骨滴下来。";
    private const string RightActor = "阿青推开木门。";
    private const string WrongActor = "阿远推开木门。";
    private const string UnrelatedEdit = """{"edits":[{"before":"船靠岸了。","after":"渡船靠岸了。"}]}""";

    [Fact]
    public void RejectMixedDuplicateNumeralsInRepair()
    {
        var patch = JsonSerializer.Serialize(new { edits = new[] { new { before = "剩两人", after = "剩两2人" } } });
        Assert.Null(DraftRepairPatch.Apply("店里只剩两人。",patch).Text);
    }

    [Theory]
    [InlineData("小姚打开木门", "小姚说了句“小心”，转过身，打开了通往院子的木门。", "打开了通往院子的木门", null, true)]
    [InlineData("小姚打开木门", "小姚转过身，小唐打开木门。", "打开木门", null, false)]
    [InlineData("小姚打开木门", "小唐让小姚转过身，打开木门。", "打开木门", null, false)]
    [InlineData("小姚打开木门", "小姚看了一眼木门。小唐打开了门。", "小唐打开了门", null, false)]
    [InlineData("小姚打开木门", "小唐听到小姚喊声后打开木门。", "小唐听到小姚喊声后打开木门", null, false)]
    [InlineData("小姚第一次伸手没接住茶盏，第二次接住了茶盏", "小姚没接住茶盏。茶盏转了半圈，停住不动了。她俯身握住茶盏。", "小姚没接住茶盏", "她俯身握住茶盏", false)]
    [InlineData("小姚第一次伸手没接住茶盏，第二次接住了茶盏", "小姚没接住茶盏。茶盏还没停住，她俯身接住了茶盏。", "小姚没接住茶盏", "她俯身接住了茶盏", true)]
    [InlineData("小姚打开木门", "小唐出去了。他推开木门。", "他推开木门", null, false)]
    [InlineData("小姚打开木门", "小唐走到门口，拉开门闩，木门朝外推开，人跨出去。", "拉开门闩，木门朝外推开，人跨出去", null, false)]
    [InlineData("小姚打开木门", "木门上了锁。小姚打开了门。", "小姚打开了门", null, false)]
    [InlineData("小姚打开木门", "小姚把木门朝外推开。", "小姚把木门朝外推开", null, true)]
    [InlineData("小姚打开木门", "小唐把木门朝外推开。", "小唐把木门朝外推开", null, false)]
    [InlineData("小姚打开木门", "木门被小姚推开。", "木门被小姚推开", null, true)]
    [InlineData("小姚打开木门", "小姚走到门口，把木门打开。", "小姚走到门口，把木门打开。", null, true)]
    [InlineData("小姚打开木门", "小姚走到门口，将木门推开。", "将木门推开", null, true)]
    [InlineData("小姚打开木门", "小唐让小姚走到门口，把木门打开。", "把木门打开", null, false)]
    [InlineData("小姚打开木门", "小姚走到门口，小唐把木门打开。", "小唐把木门打开", null, false)]
    [InlineData("小姚打开木门", "小姚走到门口，想把木门打开。", "想把木门打开", null, false)]
    [InlineData("小姚第一次伸手没接住茶盏，第二次接住了茶盏", "小姚没接住茶盏。茶盏停在桌上。小姚拾起来又抛出，第二次接住了茶盏。", "小姚没接住茶盏", "第二次接住了茶盏", false)]
    [InlineData("小姚第一次伸手没接住茶盏，第二次接住了茶盏", "小姚没接住茶盏。茶盏沿着桌边滚动，她第二次接住了茶盏。", "小姚没接住茶盏", "第二次接住了茶盏", true)]
    [InlineData("小姚打开木门", "小姚打开了门。", "小姚打开了门", null, false)]
    [InlineData("小姚打开木门", "小姚打开了走廊尽头的木门。", "小姚打开了走廊尽头的木门", null, true)]
    [InlineData("小姚打开木门", "小姚把钥匙插进锁孔，推开木门。", "小姚把钥匙插进锁孔，推开木门", null, true)]
    [InlineData("小姚打开木门", "小姚将钥匙插入锁眼，拉开木门。", "拉开木门", null, true)]
    [InlineData("小姚打开木门", "小唐把钥匙插进锁孔，推开木门。", "推开木门", null, false)]
    [InlineData("小姚打开木门", "小唐让小姚把钥匙插进锁孔，推开木门。", "推开木门", null, false)]
    [InlineData("小姚打开木门", "小姚把钥匙插进锁孔，小唐推开木门。", "推开木门", null, false)]
    [InlineData("小姚打开木门", "小姚把钥匙插进锁孔，没推开木门。", "推开木门", null, false)]
    [InlineData("小姚打开木门", "小唐叫小姚伸手，推开木门。", "推开木门", null, false)]
    [InlineData("小姚打开木门", "小唐让小姚推开木门。", "小唐让小姚推开木门", null, false)]
    [InlineData("小姚打开木门", "小姚伸手，推开木门。", "推开木门", null, true)]
    [InlineData("小姚打开木门", "小姚把钥匙插进锁孔。推开木门。", "推开木门", null, false)]
    public async Task ParagraphReviewAction(string goal,string text,string first,string? second,bool pass)
    {
        var raw = ReviewForFirstPoint(JsonSerializer.Serialize(second is null ? new[] { first } : new[] { first,second }));
        var result = await new SemanticJudge(new ScriptedClient(raw,raw), NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(new ChapterContract { MustIncludePoints = [goal] }, text, default);
        Assert.Equal(pass,result.Passed);
        Assert.Equal(!pass,result.ReviewUnavailable);
    }
    private static DraftParagraphAudit Audit() => new(0, ChapterStoryText.Fingerprint(TestChapter), 3, 3, 1, true,
        [new(2, "conflict", 1, WrongActor, "动作主体错误")]);

    private static readonly string ActorPatch = JsonSerializer.Serialize(new { edits = new[] { new { before = WrongActor, after = RightActor } } });
    private const string Complete = """{"checked":[1,2,3],"issues":[]}""";
    private const string Conflict = """{"checked":[1,2,3],"issues":[{"paragraph":2,"kind":"conflict","point":1,"quote":"阿远推开木门。","reason":"禁止发送的评语"}]}""";

    [Fact]
    public void ParagraphReviewCannotChangeUnrelatedParagraph()
    {
        var scope = Audit();
        Assert.Null(DraftRepairPatch.Apply(TestChapter, UnrelatedEdit, scope).Text);
        Assert.Null(DraftRepairPatch.Apply(TestChapter + " ", ActorPatch, scope).Text);
        Assert.Null(DraftRepairPatch.Apply(TestChapter, ActorPatch, scope with { Complete = false }).Text);
        Assert.Null(DraftRepairPatch.Apply(TestChapter, ActorPatch, scope with { Reviewed = 2 }).Text);
        Assert.Null(DraftRepairPatch.Apply(TestChapter, ActorPatch,
            scope with { Issues = [scope.Issues[0] with { Paragraph = 3 }] }).Text);
        Assert.Equal(TestChapter.Replace(WrongActor, RightActor), DraftRepairPatch.Apply(TestChapter, ActorPatch, scope).Text);
    }

    [Theory]
    [InlineData("missing", "阿远推开木门。", "阿远推开木门。")]
    [InlineData("contradicted", "阿远推开木门。", "木门")]
    [InlineData("contradicted", "木门", "阿远推开木门。")]
    public async Task ParagraphReviewRejectsMissingOrPartialRepairAnchors(string finding, string paragraph, string whole)
    {
        var ctx = Sample();
        var client = new ScriptedClient(Conflict.Replace(WrongActor, paragraph),
            ReviewForFirstPoint(JsonSerializer.Serialize(new[] { whole })).Replace("supported", finding));
        Assert.True(await new ParagraphReviewStep(Flags(), client).ExecuteAsync(ctx, default));
        var judge = new SemanticJudge(client, NullLogger<SemanticJudge>.Instance);
        Assert.False(await new SemanticJudgeStep(judge, NullLogger<SemanticJudgeStep>.Instance).ExecuteAsync(ctx, default));
        Assert.True(ctx.ShouldAbort);
        Assert.Equal(TestChapter, ctx.DraftText);
        Assert.Equal(2, client.Prompts.Count);
    }

    [Fact]
    public async Task ParagraphReviewRejectsUnrelatedSentenceAsAliasConflict()
    {
        var ctx = Sample();
        ctx.Contract = new ChapterContract { GenerationMode = Domain.Enums.GenerationMode.Original, MustIncludePoints = ["阿远又名阿松"] };
        var client = new ScriptedClient(Conflict,
            ReviewForFirstPoint("""["阿远推开木门。"]""").Replace("supported", "contradicted"));
        var judge = new SemanticJudge(client, NullLogger<SemanticJudge>.Instance);
        Assert.True(await new ParagraphReviewStep(Flags(), client).ExecuteAsync(ctx, default));
        Assert.False(await new SemanticJudgeStep(judge, NullLogger<SemanticJudgeStep>.Instance).ExecuteAsync(ctx, default));
        Assert.Equal("VALIDATION_REJECTED", ctx.FailureCode);
        Assert.Equal(TestChapter, ctx.DraftText);
    }

    private static DraftPipelineContext Sample() => new()
    {
        DraftText = TestChapter,
        DraftSummary = "旧摘要",
        Contract = new ChapterContract { GenerationMode = Domain.Enums.GenerationMode.Original, MustIncludePoints = ["阿青打开木门"] },
        Trace = new() { BuildVersion = "test", OriginalDraft = TestChapter },
        RepairContext = "可公开背景",
        ReviewContext = "绝密线索"
    };

    private static IConfiguration Flags() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
    {
        ["Drafting:ParagraphReview"] = "true",
        ["Drafting:ScenePlan"] = "true"
    }).Build();

    [Theory]
    [InlineData("malformed")]
    [InlineData("""{"checked":[1,3],"issues":[]}""")]
    [InlineData("""{"checked":[1,2,2,3],"issues":[]}""")]
    [InlineData("""{"checked":[1,2,3],"issues":[null]}""")]
    [InlineData("""{"checked":[1,2,3],"issues":[{"paragraph":1,"kind":"conflict","point":1,"quote":"阿远推开木门。","reason":"跨段"}]}""")]
    [InlineData("""{"checked":[1,2,3],"issues":[{"paragraph":2,"kind":"conflict","point":2,"quote":"阿远推开木门。","reason":"无此要点"}]}""")]
    public async Task ParagraphReviewRefusesIncompleteOrMisplacedEvidence(string response)
    {
        var ctx = Sample();
        var client = new ScriptedClient(response);
        Assert.False(await new ParagraphReviewStep(Flags(), client).ExecuteAsync(ctx, default));
        Assert.Equal("VALIDATION_UNAVAILABLE", ctx.FailureCode);
        Assert.Equal(TestChapter, ctx.DraftText);
        Assert.False(Assert.Single(ctx.Trace!.ParagraphAudits).Complete);
    }

    [Theory]
    [InlineData(true, true, "阿远推开木门。")]
    [InlineData(true, true, "阿远推开木门")]
    [InlineData(false, true, "阿远推开木门。")]
    [InlineData(true, false, "阿远推开木门。")]
    public async Task ParagraphReviewRepairMustSurviveBothChecks(bool correct, bool clean, string evidence)
    {
        var negative = ReviewForFirstPoint(JsonSerializer.Serialize(new[] { evidence })).Replace("supported", "contradicted");
        var positive = ReviewForFirstPoint("""["阿青推开木门。"]""");
        var ctx = Sample();
        var client = new ScriptedClient(Conflict, negative,
            correct ? ActorPatch : """{"edits":[{"before":"阿远推开木门。","after":"阿远亲手推开木门。"}]}""",
            correct ? positive : negative.Replace("阿远推开", "阿远亲手推开"), clean ? Complete : "{}");
        var judge = new SemanticJudge(client, NullLogger<SemanticJudge>.Instance);
        Assert.True(await new ParagraphReviewStep(Flags(), client).ExecuteAsync(ctx, default));
        Assert.True(await new SemanticJudgeStep(judge, NullLogger<SemanticJudgeStep>.Instance).ExecuteAsync(ctx, default));
        Assert.Equal(correct && clean,
            await new TargetedRepairStep(client, judge, NullLogger<TargetedRepairStep>.Instance).ExecuteAsync(ctx, default));
        Assert.Equal(correct && clean ? TestChapter.Replace(WrongActor,RightActor) : TestChapter, ctx.DraftText);
        Assert.Equal(correct && clean ? null : "旧摘要", ctx.DraftSummary);
        Assert.DoesNotContain("绝密线索", client.Prompts[0]);
        Assert.DoesNotContain("禁止发送的评语", client.Prompts[2]);
        Assert.DoesNotContain("绝密线索", client.Prompts[2]);
        Assert.Equal(correct && clean, ctx.DraftValidated);
    }

    [Fact]
    public async Task RetractedConflictCannotAuthorizeAnEdit()
    {
        var ctx = Sample();
        var client = new ScriptedClient(Conflict.Replace("禁止发送的评语", "不应判为冲突。属于误报，删除该条。"));
        Assert.False(await new ParagraphReviewStep(Flags(), client).ExecuteAsync(ctx, default));
        Assert.Equal("VALIDATION_UNAVAILABLE", ctx.FailureCode);
        Assert.True(ctx.RequiresReview);
        Assert.Equal(TestChapter, ctx.DraftText);
        Assert.Single(client.Prompts);
    }

    [Fact]
    public async Task ParagraphReaderReceivesTheAuthorsConflictButNotReviewerOnlyNotes()
    {
        var ctx = Sample();
        ctx.Contract = new ChapterContract { Conflict = "双方争论是否交出信物" };
        var client = new ScriptedClient(Complete);
        Assert.True(await new ParagraphReviewStep(Flags(), client).ExecuteAsync(ctx, default));
        Assert.Contains("双方争论是否交出信物", client.Prompts[0]);
        Assert.DoesNotContain("绝密线索", client.Prompts[0]);
    }

    [Fact]
    public async Task ParagraphReviewStyleNeverAuthorizesAnEdit()
    {
        var ctx = Sample();
        var client = new ScriptedClient(Conflict.Replace("conflict","style").Replace("\"point\":1", "\"point\":0"),
            ReviewForFirstPoint("""["阿远推开木门。"]""").Replace("supported", "contradicted"));
        Assert.True(await new ParagraphReviewStep(Flags(),client).ExecuteAsync(ctx,default));
        var judge = new SemanticJudge(client, NullLogger<SemanticJudge>.Instance);
        Assert.False(await new SemanticJudgeStep(judge, NullLogger<SemanticJudgeStep>.Instance).ExecuteAsync(ctx,default));
        Assert.Equal(0, ctx.RepairRounds);
    }

    [Fact]
    public async Task ParagraphReviewBatchesWholeLinesWithReadOnlyOverlap()
    {
        var ctx = Sample();
        ctx.DraftText = string.Join("\n", Enumerable.Range(1,101).Select(i => $"原文{i}。"));
        var client = new ScriptedClient(JsonSerializer.Serialize(new { @checked = Enumerable.Range(1,100), issues = Array.Empty<int>() }),
            """{"checked":[101],"issues":[]}""");
        Assert.True(await new ParagraphReviewStep(Flags(),client).ExecuteAsync(ctx, default));
        Assert.Contains("P100 原文100。",client.Prompts[1]);
        Assert.Equal(101,ctx.ParagraphReview!.Reviewed);
    }

    [Fact]
    public async Task ParagraphReviewBalanceRetryCitesCompleteEvidenceFromOneVersion()
    {
        string[] quotes = ["舱内两人","小陈出门","小陈回屋","最后舱内又是两个人"];
        var full = ReviewForFirstPoint(JsonSerializer.Serialize(quotes)).Replace("\"basis\":\"direct\"",
            """ "basis":"balance","scope":"alive_here","changes":["exit","enter"] """);
        var incomplete = ReviewForFirstPoint(JsonSerializer.Serialize(quotes.Where((_,i) => i != 2))).Replace("\"basis\":\"direct\"",
            """ "basis":"balance","scope":"alive_here","changes":["exit","enter"] """);
        foreach (var recovered in new[] {true,false})
        {
            var client = new ScriptedClient(incomplete, recovered ? full : incomplete);
            var result = await new SemanticJudge(client,NullLogger<SemanticJudge>.Instance).JudgeAsync(
                new ChapterContract { MustIncludePoints = ["小陈走出船舱后返回，最后舱内仍只有小陈和小何两人"] },
                string.Join("。\n",quotes),default);
            Assert.Equal(recovered,result.Passed);
            Assert.Contains("仅用于查找",client.Prompts[1]);
            Assert.Equal(!recovered,result.ReviewUnavailable);
        }
    }

    [Fact]
    public async Task ScenePairKeepsTheCompiledAuthorBoundary()
    {
        var ctx = Sample();
        ctx.PromptVariables["chapter_boundary"] = "隔离边界：不得由现象断定原因。";
        var client = new ScriptedClient(OpeningJson);
        Assert.True(await CreatePairStep(client).ExecuteAsync(ctx, default));
        Assert.Contains("不得由现象断定原因", Assert.Single(client.Prompts));
        Assert.Contains("不得由现象断定原因", ctx.RenderedUserPrompt);
        Assert.DoesNotContain("绝密线索", ctx.RenderedUserPrompt);
    }

    private static ScenePlanStep SequenceStep(ScriptedClient client) => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Drafting:ScenePlan"] = "sequence" })
        .Build(), client, new TestTokenCount());

    [Fact]
    public async Task SequenceUsesOriginalIndexesAndDoesNotGenerateItsOwnFacts()
    {
        var ctx = Sample();
        ctx.DraftText = null;
        ctx.Contract = new ChapterContract { GenerationMode = Domain.Enums.GenerationMode.Original,
            SceneGoal = "追索来历，约1800字。", Conflict = "两人争执要不要开窗",
            MustIncludePoints = ["阿青又名小莲", "阿青打开木窗", "【章末逐字】天亮了。",
                "小陈走出船舱后返回，最后舱内仍只有小陈和阿青两人", "阿青发现票根"] };
        ctx.RenderedUserPrompt = "写手模板";
        ctx.PromptVariables["chapter_boundary"] = "不得由现象断定原因";
        var client = new ScriptedClient("""{"scene_text":"天亮了。"}""");
        var step = SequenceStep(client);
        Assert.True(step.ShouldExecute(ctx));
        Assert.True(await step.ExecuteAsync(ctx, default));
        Assert.Empty(client.Prompts);
        var u = ctx.RenderedUserPrompt!;
        Assert.Contains("可公开背景", u);
        Assert.Contains("不得由现象断定原因", u);
        Assert.DoesNotContain("绝密线索", u);
        Assert.Contains("两人争执要不要开窗", u);
        Assert.Contains("1800字", u);
        Assert.Contains("小莲", u);
        Assert.Contains("阿青打开木窗", u);
        Assert.Contains("小陈返回船舱", u);
        Assert.Contains("5. 阿青发现票根", u);
        Assert.Contains("4. 小陈走出船舱", u);
        Assert.Contains("3. 正文必须", u);
        Assert.True(u.IndexOf("5. 阿青", StringComparison.Ordinal) < u.IndexOf("4. 小陈", StringComparison.Ordinal));
        Assert.True(u.IndexOf("4. 小陈", StringComparison.Ordinal) < u.IndexOf("3. 正文", StringComparison.Ordinal));
        Assert.Equal(u, ctx.Trace!.WriterInput!.UserPrompt);
        Assert.True(await new LlmGenerateStep(client, NullLogger<LlmGenerateStep>.Instance).ExecuteAsync(ctx, default));
        Assert.Single(client.Prompts);
        Assert.Equal("天亮了。", ctx.DraftText);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SequenceSkipsReferenceAndEmptyRequirements(bool reference, bool empty)
    {
        var ctx = Sample();
        ctx.RenderedUserPrompt = "原输入";
        ctx.Contract = new ChapterContract { GenerationMode = Domain.Enums.GenerationMode.Original,
            ReferenceText = reference ? "作者参考" : null, MustIncludePoints = empty ? [] : ["走到门口"] };
        Assert.False(SequenceStep(new ScriptedClient()).ShouldExecute(ctx));
    }

    [Fact]
    public async Task SequenceRejectsExcessBudgetWithoutChangingInputOrCallingWriter()
    {
        var ctx = Sample();
        ctx.RenderedUserPrompt = "原输入";
        ctx.Budget = TokenBudget.CreateDefault(8001,8000);
        var client = new ScriptedClient();
        Assert.False(await SequenceStep(client).ExecuteAsync(ctx, default));
        Assert.Equal("INPUT_TOO_LARGE", ctx.FailureCode);
        Assert.Equal("原输入", ctx.RenderedUserPrompt);
        Assert.Empty(client.Prompts);
    }

    private static ScenePlanStep CreatePairStep(ScriptedClient client) => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Drafting:ScenePlan"] = "true",
            ["Drafting:ScenePair"] = "true" }).Build(), client, new TestTokenCount());

    private const string OpeningJson = """{"motive":"找人","price":"错过末班车","scene_text":"阿青打开木门。她低头看了看手上那张刚买的车票。"}""";

    [Fact]
    public async Task ScenePairCarriesProseButDoesNotPublishHalfADraft()
    {
        var ctx = Sample();
        ctx.DraftText = null;
        ctx.RenderedUserPrompt = "写手模板";
        ctx.RenderedSystemPrompt = "写作";
        var client = new ScriptedClient(OpeningJson, """{"scene_text":"她把票塞到弟弟手里。","summary":"阿青让出车票。"}""");
        Assert.True(await CreatePairStep(client).ExecuteAsync(ctx,default));
        Assert.Null(ctx.DraftText);
        Assert.True(await new LlmGenerateStep(client, NullLogger<LlmGenerateStep>.Instance).ExecuteAsync(ctx, default));
        Assert.Equal(2, client.Prompts.Count);
        Assert.All(client.Prompts, p => { Assert.Contains("可公开背景",p); Assert.DoesNotContain("绝密线索",p); });
        Assert.Contains("那张刚买的车票",client.Prompts.Last());
        Assert.Equal("阿青打开木门。她低头看了看手上那张刚买的车票。\n\n她把票塞到弟弟手里。",ctx.DraftText);
        Assert.Equal(ctx.DraftText,ctx.Trace!.OriginalDraft);
        Assert.Equal("阿青让出车票。",ctx.DraftSummary);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"scene_text":"阿青打开木门。她低头看了看手上那张刚买的车票。"}""")]
    [InlineData("""{"scene_text":""}""")]
    public async Task ScenePairRejectsMalformedOrRepeatedContinuation(string reply)
    {
        var ctx = Sample();
        ctx.DraftText = null;
        ctx.RenderedUserPrompt = "允许";
        ctx.RenderedSystemPrompt = "写作";
        var client = new ScriptedClient(OpeningJson, reply);
        Assert.True(await CreatePairStep(client).ExecuteAsync(ctx, default));
        Assert.False(await new LlmGenerateStep(client, NullLogger<LlmGenerateStep>.Instance).ExecuteAsync(ctx, default));
        Assert.Null(ctx.DraftText);
    }

    [Fact]
    public async Task ScenePairReservesLiteralEndingAndRejectsBrokenOpening()
    {
        var ctx = Sample();
        ctx.Contract = new ChapterContract { GenerationMode = Domain.Enums.GenerationMode.Original,
            MustIncludePoints = ["阿青打开木门", "【章末逐字】天亮了。"] };
        ctx.RenderedSystemPrompt = "写作";
        ctx.RenderedUserPrompt = "允许";
        var client = new ScriptedClient(OpeningJson);
        Assert.True(await CreatePairStep(client).ExecuteAsync(ctx, default));
        Assert.DoesNotContain("天亮了",Assert.Single(client.Prompts));
        Assert.Contains("天亮了",ctx.RenderedUserPrompt);

        var bad = Sample();
        var invalid = new ScriptedClient("""{"price":"无","motive":"无"}""");
        Assert.False(await CreatePairStep(invalid).ExecuteAsync(bad,default));
        Assert.Equal("SCENE_PLAN_INVALID",bad.FailureCode);
        Assert.Null(bad.OpeningScene);
    }

    [Theory]
    [InlineData("舱里仍只有小何和小陈两人。", false)]
    [InlineData("小何翻了页。\n舱内还是只有他们两个人。", false)]
    [InlineData("舱内只剩小何一个人。", true)]
    [InlineData("她望着窗外。岸上只剩两个人。", true)]
    [InlineData("船尾休息室里只有两个人。", true)]
    [InlineData("她念道：“天黑了。舱内仍只有两人。”", true)]
    [InlineData("如果舱内仍只有两人，她就离开。", true)]
    [InlineData("舱内只有两人份的干粮。", true)]
    [InlineData("舱内仍只有两个人吗？", true)]
    public async Task BalanceChecksHeadcountDuringAbsence(string between, bool pass)
    {
        string[] quotes = ["舱内两人", "小陈出门。", "小陈回屋", "舱里又只剩小陈和小何两人"];
        var full = ReviewForFirstPoint(JsonSerializer.Serialize(quotes)).Replace("\"basis\":\"direct\"",
            """ "basis":"balance","scope":"alive_here","changes":["exit","enter"] """);
        var result = await new SemanticJudge(new ScriptedClient(full, full), NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(new ChapterContract { MustIncludePoints = ["小陈走出船舱后返回，最后舱内仍只有小陈和小何两人"] },
                $"舱内两人。小陈出门。{between}小陈回屋。舱里又只剩小陈和小何两人。", default);
        Assert.Equal(pass, result.Passed);
        Assert.Equal(!pass, result.ReviewUnavailable);
    }

    [Theory]
    [InlineData("他走出去，反手带上了门。", false)]
    [InlineData("他没走出去。", true)]
    [InlineData("他把门打开，却没有走出去。", true)]
    [InlineData("他说：“他走出去，反手带上了门。”", true)]
    public async Task BalanceCannotOmitAnExitBeforeTheClosingCount(string between,bool pass)
    {
        string[] quotes = ["舱内两人","小陈出门。","小陈回屋","舱里又只剩小陈和小何两人"];
        var full = ReviewForFirstPoint(JsonSerializer.Serialize(quotes)).Replace("\"basis\":\"direct\"",
            """ "basis":"balance","scope":"alive_here","changes":["exit","enter"] """);
        var result = await new SemanticJudge(new ScriptedClient(full,full),NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(new ChapterContract { MustIncludePoints = ["小陈走出船舱后返回，最后舱内仍只有小陈和小何两人"] },
                $"舱内两人。小陈出门。小陈回屋。{between}舱里又只剩小陈和小何两人。",default);
        Assert.Equal(pass,result.Passed);
        Assert.Equal(!pass,result.ReviewUnavailable);
    }

    [Theory]
    [InlineData("小陈出门时把门带严。小何独自坐在桌边。", false)]
    [InlineData("小何出门，脚步远了。", false)]
    [InlineData("小陈说：“明天小何出门时记得锁门。”", true)]
    [InlineData("小陈没有出门。", true)]
    [InlineData("小陈把出门的念头压了下来。", true)]
    [InlineData("小陈出门的那一刻还记得吗？", true)]
    [InlineData("小陈出门前先给小何倒茶。", true)]
    [InlineData("她跨过门槛。门在身后关了。", false)]
    [InlineData("“我去看灯。”她说，然后跨出门外。", false)]
    [InlineData("他转身走出船舱。", false)]
    [InlineData("屋里只剩小陈一个人。", false)]
    [InlineData("门合上了。舱内只剩一人。", false)]
    [InlineData("她跨过门槛前停住了。", true)]
    [InlineData("“她跨过门槛。”他念出了最后一句。", true)]
    [InlineData("他没跨出门外。", true)]
    [InlineData("她走出阴影，推开窗。", true)]
    [InlineData("她心想，屋里只剩一人就糟了。", true)]
    [InlineData("柜子里只剩一人份的干粮。", true)]
    [InlineData("屋里只有两个人。", true)]
    [InlineData("小陈跨过了门槛。", false)]
    [InlineData("他走出休息室。", false)]
    [InlineData("“如果明早，屋内只剩一人，怎么办？”", true)]
    public async Task RoundTripMustStillHoldAtTheEnd(string suffix,bool pass)
    {
        string[] quotes = ["舱内两人","小陈出门。","小陈回屋","舱里又只剩小陈和小何两人"];
        var full = ReviewForFirstPoint(JsonSerializer.Serialize(quotes)).Replace("\"basis\":\"direct\"",
            """ "basis":"balance","scope":"alive_here","changes":["exit","enter"] """);
        var result = await new SemanticJudge(new ScriptedClient(full,full),NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(new ChapterContract { MustIncludePoints = ["小陈走出船舱后返回，最后舱内仍只有小陈和小何两人"] },
                "舱内两人。小陈出门。小陈回屋。舱里又只剩小陈和小何两人。\n"+suffix,default);
        Assert.Equal(pass,result.Passed);
        Assert.Equal(!pass,result.ReviewUnavailable);
    }

    [Fact]
    public async Task EachSceneHasOneLengthAndCarriesEndState()
    {
        var ctx = Sample();
        ctx.Contract = new ChapterContract { GenerationMode = Domain.Enums.GenerationMode.Original,
            SceneGoal = "约1800字，争夺一封900字的信。", MustIncludePoints = ["小陈走出船舱后返回，最后舱内仍只有小陈和小何两人"] };
        var client = new ScriptedClient(OpeningJson);
        Assert.True(await CreatePairStep(client).ExecuteAsync(ctx,default));
        var first = Assert.Single(client.Prompts);
        Assert.DoesNotContain("1800字",first);
        Assert.Contains("约720字",first);
        Assert.Contains("900字的信",first);
        Assert.Contains("最后舱内仍只有小陈和小何两人",ctx.RenderedUserPrompt);
    }

    [Theory]
    [InlineData("小陈走出船舱后返回，最后舱内仍只有小陈和小何两人", "小陈返回船舱")]
    [InlineData("小何拒绝交出船票", "小何拒绝交出船票")]
    public async Task ReserveDecisionAndFinalMovementForContinuation(string last, string proof)
    {
        var ctx = Sample();
        ctx.Contract = new ChapterContract { GenerationMode = Domain.Enums.GenerationMode.Original,
            SceneGoal = "赶船，约1800字。", MustIncludePoints = ["小陈打开舱门", "小何找到船票", last] };
        var client = new ScriptedClient(OpeningJson);
        Assert.True(await CreatePairStep(client).ExecuteAsync(ctx, default));
        var first = Assert.Single(client.Prompts);
        Assert.DoesNotContain("，。", first);
        Assert.Contains("小陈打开舱门", first);
        Assert.Contains("小何找到船票", first);
        Assert.DoesNotContain(last, first);
        Assert.Contains(proof, ctx.RenderedUserPrompt);
        Assert.DoesNotContain("不再安排出入",ctx.RenderedSystemPrompt);
    }

    [Fact]
    public async Task KeepAtomicEventsAndExactEndingDistinct()
    {
        var ctx = Sample();
        ctx.Contract = new ChapterContract { GenerationMode = Domain.Enums.GenerationMode.Original,
            MustIncludePoints = ["小陈又名阿渡", "小陈走出舱门后返回，最后舱内仍只有小陈和小何两人", "小何打开木窗", "【章末逐字】天亮了。"] };
        var client = new ScriptedClient(OpeningJson);
        Assert.True(await CreatePairStep(client).ExecuteAsync(ctx, default));
        var first = Assert.Single(client.Prompts);
        Assert.Contains("阿渡", first);
        Assert.Contains("小何打开木窗", first);
        Assert.DoesNotContain("走出舱门",first);
        Assert.DoesNotContain("天亮了",first);
        Assert.Contains("走出舱门",ctx.RenderedUserPrompt);
        Assert.Contains("天亮了",ctx.RenderedUserPrompt);
    }

    [Theory]
    [InlineData("""{"layout":"窗边","drives":"查清来历","beats":["开门","看票","迟疑","交票"]}""", true)]
    [InlineData("""{"layout":"窗边","drives":"查清来历","beats":["开门",null,"交票"]}""", false)]
    [InlineData("""{"layout":"窗边","drives":"查清来历","beats":["开门","开门","交票"]}""", false)]
    [InlineData("""{"layout":"","drives":"查清来历","beats":["开门","看票","迟疑"]}""", false)]
    public async Task RehearsalKeepsTheWholeChapterInOneWriterRequest(string plan,bool ok)
    {
        var ctx = Sample();
        ctx.Contract = new ChapterContract { GenerationMode = Domain.Enums.GenerationMode.Original,
            SceneGoal = "约1600字。", MustIncludePoints = ["阿青打开木门", "【章末逐字】天亮了。"] };
        ctx.DraftText = null;
        ctx.RenderedSystemPrompt = "写作";
        ctx.RenderedUserPrompt = "作者计划";
        var flags = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Drafting:ScenePlan"] = "rehearsal" }).Build();
        var client = new ScriptedClient(plan, """{"scene_text":"阿青打开木门。天亮了。","summary":"天明"}""");
        var step = new ScenePlanStep(flags, client, new TestTokenCount());
        Assert.True(step.ShouldExecute(ctx));
        Assert.Equal(ok, await step.ExecuteAsync(ctx,default));
        Assert.Null(ctx.OpeningScene);
        Assert.Null(ctx.DraftText);
        if (!ok)
        {
            Assert.Equal("SCENE_PLAN_INVALID",ctx.FailureCode);
            Assert.Single(client.Prompts);
            return;
        }
        Assert.Contains("写足1600字",ctx.RenderedUserPrompt);
        Assert.Contains("交票",ctx.RenderedUserPrompt);
        Assert.True(await new LlmGenerateStep(client, NullLogger<LlmGenerateStep>.Instance).ExecuteAsync(ctx,default));
        Assert.Equal("阿青打开木门。天亮了。",ctx.Trace!.OriginalDraft);
        Assert.All(client.Prompts, prompt =>
        {
            Assert.Contains("可公开背景",prompt);
            Assert.DoesNotContain("绝密线索",prompt);
            Assert.Contains("阿青打开木门",prompt);
            Assert.Contains("天亮了",prompt);
        });
    }

    [Theory]
    [InlineData("""{"yes":"保住座位","no":"留给迟到的人","turn":"把票留在桌上","layout":"另换场地","beats":["擅改事件"]}""",true)]
    [InlineData("""{"yes":"保住座位","no":"保住座位","turn":"停下"}""",false)]
    [InlineData("""{"yes":"保住座位","turn":"停下"}""",false)]
    public async Task AuthorConflictCannotBeReplacedByRehearsal(string response, bool ok)
    {
        var ctx = Sample();
        ctx.Contract = new ChapterContract { GenerationMode = Domain.Enums.GenerationMode.Original,
            Conflict = "两人争论要不要让座。", PlanSummary = "两人在候车室。", MustIncludePoints = ["阿青打开木门"] };
        ctx.RenderedUserPrompt = "写作";
        var flags = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Drafting:ScenePlan"] = "rehearsal" }).Build();
        var client = new ScriptedClient(response);
        Assert.Equal(ok,await new ScenePlanStep(flags, client, new TestTokenCount()).ExecuteAsync(ctx,default));
        Assert.Contains("两人争论要不要让座。",Assert.Single(client.Prompts));
        if (!ok) return;
        var prompt = ctx.RenderedUserPrompt!;
        Assert.DoesNotContain("另换场地",prompt);
        Assert.DoesNotContain("擅改事件",prompt);
        Assert.DoesNotContain("绝密线索",prompt);
        Assert.Contains("保住座位",prompt);
        Assert.Contains("阿青打开木门",prompt);
        Assert.True(prompt.LastIndexOf("两人争论要不要让座。",StringComparison.Ordinal) >
                    prompt.IndexOf("把票留在桌上",StringComparison.Ordinal));
    }

    private sealed class TestTokenCount : MuseSpace.Application.Abstractions.Llm.ITokenCounter
    {
        public int CountTokens(string text) => text.Length;
    }

    [Theory]
    [InlineData("[1]",true)]
    [InlineData("[2]",false)]
    [InlineData("[1,1]",false)]
    [InlineData("[]",false)]
    public async Task ScenePlanningUsesOnlyWriterInputAndCoversOnce(string indexes,bool valid)
    {
        var ctx = Sample();
        ctx.RenderedUserPrompt = "写手模板要求输出 scene_text";
        ctx.RenderedSystemPrompt = "写作";
        var client = new ScriptedClient("""{"motive":"迟疑","beats":[{"turn":"抉择","points":POINTS},{"turn":"代价","points":[]}],"consequence":"决定"}""".Replace("POINTS",indexes));
        Assert.False(new ScenePlanStep(new ConfigurationBuilder().Build(),client,new TestTokenCount()).ShouldExecute(ctx));
        var step = new ScenePlanStep(Flags(),client,new TestTokenCount());
        Assert.True(step.ShouldExecute(ctx));
        Assert.Equal(valid, await step.ExecuteAsync(ctx,default));
        var input = Assert.Single(client.Prompts);
        Assert.Contains("可公开背景",input);
        Assert.Contains("1. 阿青打开木门",input);
        Assert.DoesNotContain("scene_text",input);
        Assert.DoesNotContain("绝密线索",input);
        Assert.Equal(valid,ctx.RenderedUserPrompt.Contains("阿青打开木门"));
    }
}
