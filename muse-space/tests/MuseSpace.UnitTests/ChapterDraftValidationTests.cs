using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using MuseSpace.Application.Abstractions.Agents;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Abstractions.Notifications;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Application.Services.Suggestions;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Drafting.Steps;
using MuseSpace.Infrastructure.Features;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Infrastructure.Jobs.Internal;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Infrastructure.Persistence;
using MuseSpace.Infrastructure.Persistence.Entities;
using MuseSpace.Infrastructure.Persistence.Repositories;
using MuseSpace.Infrastructure.Prompt;

namespace MuseSpace.UnitTests;

public sealed partial class ChapterDraftValidationTests
{
    private const string PrematureDraft = "阿宁看着球场边的影子，冲过去并掌握了控制影子的能力。";
    private const string RepairedDraft = "阿宁看见球场边的影子抖了一下，以为是灯光，转头继续看比赛。";
    private const string Rejected = """
        {"scores":{"goal_adherence":0.6,"character_fidelity":0.9,"temporal_boundary":0.3,"continuity":0.9,"reveal_compliance":0.3},
         "violation_evidence":"提前掌握能力","repair_instruction":"只观察影子，随后继续看比赛"}
        """;
    private const string Accepted = """
        {"scores":{"goal_adherence":0.9,"character_fidelity":0.9,"temporal_boundary":0.9,"continuity":0.9,"reveal_compliance":0.9}}
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyCommitsAfterARepairPasses(bool secondRepairPasses)
    {
        await using var db = NewDb();
        var chapter = new Chapter
        {
            StoryProjectId = Guid.NewGuid(),
            StoryOutlineId = Guid.NewGuid(),
            Number = 1,
            Status = ChapterStatus.Drafting,
            DraftText = "旧草稿",
            DraftSummary = "旧草稿摘要",
        };
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var llm = new ScriptedClient(
            Rejected,
            """{"edits":[{"before":"冲过去","after":"停了一下"}]}""", Rejected,
            """{"edits":[{"before":"看着球场边的影子，停了一下并掌握了控制影子的能力","after":"看见球场边的影子抖了一下，以为是灯光，转头继续看比赛"}]}""", secondRepairPasses ? Accepted : Rejected,
            """{"accurate":false,"corrected":"阿宁看见影子晃动后继续观赛。"}""");
        var judge = new SemanticJudge(llm, NullLogger<SemanticJudge>.Instance);
        var grounder = new DraftSummaryGrounder(llm, NullLogger<DraftSummaryGrounder>.Instance);
        var repo = new EfChapterRepository(db);
        var pipeline = new DraftPipeline(
            [
                new SemanticJudgeStep(judge, NullLogger<SemanticJudgeStep>.Instance),
                new TargetedRepairStep(llm, judge, NullLogger<TargetedRepairStep>.Instance),
                new SummaryGroundStep(grounder, NullLogger<SummaryGroundStep>.Instance),
                new CommitStep(repo, NullLogger<CommitStep>.Instance),
            ],
            NullLogger<DraftPipeline>.Instance);
        var context = new DraftPipelineContext
        {
            ProjectId = chapter.StoryProjectId,
            OutlineId = chapter.StoryOutlineId,
            ChapterId = chapter.Id,
            Contract = new ChapterContract
            {
                ProjectId = chapter.StoryProjectId,
                OutlineId = chapter.StoryOutlineId,
                ChapterId = chapter.Id,
                ChapterNumber = chapter.Number,
                PlanSummary = "看球赛时注意到影子异动，未深究",
            },
            DraftText = PrematureDraft,
            DraftSummary = "阿宁掌握了影子的能力。",
            MaxRepairRounds = 2,
            Trace = new ChapterDraftTraceResponse { BuildVersion = "test" },
        };

        await pipeline.RunAsync(context, CancellationToken.None);

        Assert.Equal(2, context.RepairRounds);
        Assert.Equal(new[] { "Rejected", "Rejected", secondRepairPasses ? "Passed" : "Rejected" },
            context.Trace.Reviews.Select(review => review.Status));
        Assert.Equal(new[] { PrematureDraft.Replace("冲过去", "停了一下"), RepairedDraft }, context.Trace.Repairs.Select(repair => repair.Output));
        Assert.Contains(context.Trace.Reviews[0].Scores, score => score.Dimension == "reveal_compliance" && score.Blocking);
        Assert.Contains("看球赛时注意到影子异动", llm.Prompts[0]);
        var persisted = await db.Chapters.AsNoTracking().SingleAsync();
        if (secondRepairPasses)
        {
            Assert.True(context.DraftValidated);
            Assert.Equal(RepairedDraft, persisted.DraftText);
            Assert.Equal("阿宁看见影子晃动后继续观赛。", persisted.DraftSummary);
            Assert.DoesNotContain("阿宁掌握了影子的能力", llm.Prompts[^1]);
        }
        else
        {
            Assert.True(context.RequiresReview);
            Assert.Equal(DraftState.Failed, context.State);
            Assert.Equal("旧草稿", persisted.DraftText);
            Assert.Equal("旧草稿摘要", persisted.DraftSummary);
        }
    }

    [Fact]
    public async Task IncompleteJudgmentAndUncorrectedSummaryAreDiscarded()
    {
        var llm = new ScriptedClient(
            """{"scores":{"goal_adherence":0.9}}""",
            """{"scores":{"goal_adherence":0.9}}""",
            """{"accurate":false,"corrected":""}""");
        var judge = new SemanticJudge(llm, NullLogger<SemanticJudge>.Instance);
        var grounder = new DraftSummaryGrounder(llm, NullLogger<DraftSummaryGrounder>.Instance);

        Assert.False((await judge.JudgeAsync(new ChapterContract(), PrematureDraft, CancellationToken.None)).Passed);
        Assert.Null(await grounder.GroundAsync(RepairedDraft, "阿宁掌握了控制影子的能力。"));
    }

    [Fact]
    public async Task WritingAndReviewUseTheFinalTextAndExcludeSupersededMemory()
    {
        await using var db = NewDb();
        var project = new StoryProject { Name = "续写回归", NarrativePerspective = "第三人称限知" };
        var outline = new StoryOutline { StoryProjectId = project.Id, Name = "第一卷" };
        var previous = new Chapter
        {
            StoryProjectId = project.Id,
            StoryOutlineId = outline.Id,
            Number = 1,
            Title = "渡口",
            DraftText = "午后货船靠了岸。",
            DraftSummary = "三月货船失踪",
            FinalText = "夜里，祠堂刚死了一个人。\n\n沈默数过，八名活人还在。\n\n斜对面门口，老人说两家的孩子同船走了。",
        };
        var otherOutline = new StoryOutline { StoryProjectId = project.Id, Name = "支线" };
        db.AddRange(project, outline, previous, otherOutline,
            new ChapterEvent
            {
                StoryProjectId = project.Id, StoryOutlineId = outline.Id, ChapterId = previous.Id,
                EventType = "Arrival", EventText = "午后到岸", SourceTextHash = ChapterStoryText.Fingerprint(previous.DraftText),
            },
            new ChapterEvent
            {
                StoryProjectId = project.Id, StoryOutlineId = outline.Id, ChapterId = previous.Id,
                EventType = "SceneState", EventText = "沈默刚问过等了多久", SourceTextHash = ChapterStoryText.Fingerprint(previous.FinalText),
            },
            new CanonFact
            {
                StoryProjectId = project.Id, StoryOutlineId = outline.Id, SourceChapterId = previous.Id,
                FactType = "WorldState", FactKey = "船的用途", FactValue = "旧稿中的货船",
            },
            new CanonFact
            {
                StoryProjectId = project.Id, StoryOutlineId = otherOutline.Id,
                FactType = "UniqueEvent", FactKey = "别处发生的事件", FactValue = "另一条故事线",
            },
            new PlotThread
            {
                StoryProjectId = project.Id, OutlineId = outline.Id,
                Visibility = PlotThreadVisibility.Chain, Title = "链内伏笔",
            });
        await db.SaveChangesAsync();

        var chapterRepo = new EfChapterRepository(db);
        var outlineRepo = new EfStoryOutlineRepository(db);
        var events = new EfChapterEventRepository(db);
        var context = new DraftPipelineContext
        {
            Contract = new ChapterContract
            {
                ProjectId = project.Id, OutlineId = outline.Id, ChapterNumber = 3,
                SceneGoal = "接着查问老人", PlanSummary = "查访从祠堂对门开始",
                MustIncludePoints = ["村民认出自己的灵位", "第一次借力损失体温"],
            },
            Trace = new ChapterDraftTraceResponse { BuildVersion = "test" },
        };
        var ct = CancellationToken.None;
        await new ContinuityContextStep(chapterRepo, outlineRepo, new EfStoryProjectRepository(db),
            new SharpTokenCounter(), NullLogger<ContinuityContextStep>.Instance).ExecuteAsync(context, ct);
        await new TimelineContextStep(events, chapterRepo, NullLogger<TimelineContextStep>.Instance).ExecuteAsync(context, ct);
        await new FactContextStep(new EfCanonFactRepository(db), events, chapterRepo,
            new EfPlotThreadRepository(db), outlineRepo, NullLogger<FactContextStep>.Instance).ExecuteAsync(context, ct);
        await new PromptCompileStep(new FileSystemPromptTemplateProvider(Path.Combine(AppContext.BaseDirectory, "prompts")),
            new PromptTemplateRenderer(), new EfStyleProfileRepository(db), new SharpTokenCounter(),
            NullLogger<PromptCompileStep>.Instance)
            .ExecuteAsync(context, ct);

        Assert.Equal(previous.Id, context.Contract!.ContinuationSource?.ChapterId);
        Assert.True(context.Contract.ContinuationSource?.IsFinal);
        var prompt = Assert.IsType<string>(context.RenderedUserPrompt);
        Assert.Contains("祠堂刚死了一个人", prompt);
        Assert.Contains("八名活人", prompt);
        Assert.Contains("老人说两家的孩子同船走了", prompt);
        Assert.Contains("沈默刚问过等了多久", prompt);
        Assert.Contains("村民认出自己的灵位", prompt);
        Assert.Contains("查访从祠堂对门开始", prompt);
        Assert.Contains("第三人称限知", prompt);
        Assert.DoesNotContain("午后到岸", prompt);
        Assert.DoesNotContain("三月货船失踪", prompt);
        Assert.DoesNotContain("旧稿中的货船", prompt);
        Assert.DoesNotContain("{{", prompt);
        Assert.Equal(prompt, context.Trace.WriterInput?.UserPrompt);
        Assert.Contains(context.Trace.WriterInput!.Fields, field => field is
            { Key: "must_include_points", HasValue: true, InTemplate: true });
        Assert.Contains(context.Trace.Materials, item => item.Label == "船的用途" && item.Reason == "来源正文版本已变化");
        Assert.Contains(context.Trace.Materials, item => item.Label == "别处发生的事件" && item.Reason == "属于其他大纲");
        Assert.Contains(context.Trace.Materials, item => item.Label == "链内伏笔" && item.Reason == "当前大纲未关联故事链");

        var llm = new ScriptedClient(Accepted, Accepted);
        var verdict = await new SemanticJudge(llm, NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(context.Contract, "周老八挑起扁担，因为怕别人抢走儿子的木牌。", ct, context.ReviewContext);
        Assert.False(verdict.Passed);
        Assert.Contains(verdict.Scores, score => score.DimensionName == "must_include_points" && score.IsBlocker);
        Assert.Equal(2, llm.Prompts.Count);
        Assert.All(llm.Prompts, prompt => Assert.Contains("祠堂刚死了一个人", prompt));
        Assert.Contains("第一次借力损失体温", verdict.ViolationEvidence);
        Assert.All(verdict.MustIncludeChecks, point => Assert.Null(point.Met));
        Assert.DoesNotContain("旧稿中的货船", llm.Prompts[0]);
    }

    [Fact]
    public async Task ContinuityAndMustHitEvidenceAreIndependentOfHighScoresInOtherDimensions()
    {
        const string draft = "老人读出了灵位上自己的名字，忽然向沈默扑来。";
        const string accepted = """
            {"scores":{"goal_adherence":0.9,"character_fidelity":0.9,"temporal_boundary":0.9,"continuity":0.9,"reveal_compliance":0.9},
             "must_include_checks":[{"index":1,"basis":"direct","finding":"supported","reason":"与原文一致","evidence":"老人读出了灵位上自己的名字"}]}
            """;
        var discontinuous = accepted.Replace("\"continuity\":0.9", "\"continuity\":0.2", StringComparison.Ordinal);
        var unsupported = accepted.Replace("老人读出了灵位上自己的名字", "木牌上写着儿子的名字", StringComparison.Ordinal);
        var judge = new SemanticJudge(new ScriptedClient(discontinuous, unsupported, unsupported, accepted), NullLogger<SemanticJudge>.Instance);
        var contract = new ChapterContract
        {
            MustIncludePoints = ["老人认出自己的灵位"],
            ContinuationSource = new(Guid.NewGuid(), Guid.NewGuid(), 1, "前章", true, "source"),
        };
        var ct = CancellationToken.None;

        var brokenOpening = await judge.JudgeAsync(contract, draft, ct, "前章停在祠堂对门。");
        Assert.False(brokenOpening.Passed);
        Assert.Contains(brokenOpening.Scores, score => score.DimensionName == "continuity" && score.IsBlocker);
        var unsupportedEvidence = await judge.JudgeAsync(contract, draft, ct);
        Assert.False(unsupportedEvidence.Passed);
        Assert.Contains("must_include_points", unsupportedEvidence.BlockingDimensions);
        var point = Assert.Single(unsupportedEvidence.MustIncludeChecks);
        Assert.True(point.Met);
        Assert.False(point.EvidenceFound);
        Assert.True((await judge.JudgeAsync(contract, draft, ct)).Passed);
    }

    [Theory]
    [InlineData("[\"交班的人递来布包\",\"领取栏上的勾还没干\"]", true)]
    [InlineData("\"交班的人递来布包……领取栏上的勾还没干\"", true)]
    [InlineData("[\"交班的人递来布包……领取栏上的勾还没干\"]", true)]
    [InlineData("[\"领取栏上的勾还没干\",\"交班的人递来布包\"]", true)]
    [InlineData("[\"领取栏上的勾还没干……交班的人递来布包\"]", false)]
    [InlineData("[\"交班的人递来布包\",\"领取栏上没有勾\"]", false)]
    [InlineData("[\"交班的人递来布包\",42]", false)]
    public async Task CompositeEvidenceVerifiesSeparateExcerptsIndependentlyAndKeepsOrderWithinEachExcerpt(string evidence, bool passes)
    {
        const string draft = "交班的人递来布包。沈默关上门。\n\n领取栏上的勾还没干。";
        var response = ReviewForFirstPoint(evidence);
        var client = new ScriptedClient(response, response);
        var verdict = await new SemanticJudge(client, NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(new ChapterContract { MustIncludePoints = ["交班时拿到布包，领取栏已经打勾"] },
                draft, CancellationToken.None);

        Assert.Equal(passes, verdict.Passed);
        Assert.Equal(!passes, verdict.ReviewUnavailable);
        Assert.Equal(passes ? 1 : 2, client.Prompts.Count);
        if (passes)
            Assert.Equal(new[] { "交班的人递来布包", "领取栏上的勾还没干" },
                Assert.Single(verdict.MustIncludeChecks).EvidenceExcerpts!.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("评审输出无法解析", false)]
    [InlineData("[\"远处有一条不存在的街道\"]", true)]
    public async Task UnreliableReviewIsRetriedAgainstTheSameDraft(string output, bool wrapAsEvidence = false)
    {
        var first = wrapAsEvidence ? ReviewForFirstPoint(output) : output;
        var client = new ScriptedClient(first, ReviewForFirstPoint("""["把布包递过来"]"""));
        var judge = new SemanticJudge(client, NullLogger<SemanticJudge>.Instance);
        var trace = new ChapterDraftTraceResponse { BuildVersion = "test" };
        const string prose = "他把布包递过来。";
        var context = new DraftPipelineContext
        {
            Contract = new ChapterContract { MustIncludePoints = ["交接布包"] },
            DraftText = prose,
            Trace = trace,
        };

        Assert.True(await new SemanticJudgeStep(judge, NullLogger<SemanticJudgeStep>.Instance)
            .ExecuteAsync(context, CancellationToken.None));
        Assert.True(context.DraftValidated);
        Assert.Equal(prose, context.DraftText);
        Assert.Equal(new[] { "Unavailable", "Passed" }, trace.Reviews.Select(review => review.Status));
        Assert.Equal(new[] { 1, 2 }, trace.Reviews.Select(review => review.Attempt));
        Assert.All(client.Prompts, prompt => Assert.Contains(prose, prompt));
        Assert.Empty(trace.Repairs);
    }

    [Theory]
    [InlineData("alive_here", false, false)]
    [InlineData("alive_here", true, true)]
    [InlineData("alive", false, true)]
    public async Task CountSeparatesSurvivalFromPresence(string scope, bool returns, bool passed)
    {
        var draft = "教室一共五人。甲死了。乙出门。" + (returns ? "乙回屋。" : "") + "还有四人。";
        var changes = returns ? """["death","exit","enter"]""" : """["death","exit"]""";
        var quotes = returns ? """["教室一共五人","甲死了","乙出门","乙回屋","还有四人"]"""
            : """["教室一共五人","甲死了","乙出门","还有四人"]""";
        var balance = $$""" "basis":"balance","scope":"{{scope}}","changes":{{changes}} """;
        var reply = ReviewForFirstPoint(quotes).Replace("\"basis\":\"direct\"", balance);
        var judge = new SemanticJudge(new ScriptedClient(reply, reply), NullLogger<SemanticJudge>.Instance);
        var plan = new ChapterContract { MustIncludePoints = [scope == "alive" ? "还剩四个活人" : "屋里还剩四个活人"] };
        var verdict = await judge.JudgeAsync(plan, draft, default);
        Assert.Equal(passed, verdict.Passed);
        Assert.Equal(!passed, verdict.ReviewUnavailable);
        if (!passed) Assert.Contains("场内存活应为 3 人", verdict.ViolationEvidence);
    }

    [Theory]
    [InlineData("direct", "")]
    [InlineData("alive", "乙出门")]
    [InlineData("alive_here", "乙出门")]
    [InlineData("alive_here", "乙不在")]
    [InlineData("alive_here", "甲死了")]
    public async Task LocalBalanceCannotBeBypassedByAScoreOrBrokenEvidence(string scope, string exit)
    {
        var last = scope == "direct" ? """ "basis":"direct" """
            : $$""" "basis":"balance","scope":"{{scope}}","changes":["death","exit"] """;
        var raw = ReviewForFirstPoint("""["一共五人"]""").Replace("}]}",
            $$$"""},{"index":2,{{{last}}},"finding":"supported","reason":"吻合","evidence":["一共五人","甲死了","{{{exit}}}","屋内四人"]}]}""");
        var llm = new ScriptedClient(raw, raw);
        var judge = new SemanticJudge(llm, NullLogger<SemanticJudge>.Instance);
        var ctx = new DraftPipelineContext
        {
            Contract = new ChapterContract { MustIncludePoints = ["数人，一共五人", "结尾屋内还剩四个活人"] },
            DraftText = "一共五人。甲死了。乙出门。屋内四人。",
            Trace = new ChapterDraftTraceResponse { BuildVersion = "test" }
        };
        Assert.False(await new SemanticJudgeStep(judge, NullLogger<SemanticJudgeStep>.Instance).ExecuteAsync(ctx, default));
        Assert.Equal("VALIDATION_UNAVAILABLE", ctx.FailureCode);
        Assert.All(llm.Prompts, p => Assert.Contains("第 2 项必须使用 basis=balance", p));
        Assert.Equal(2, ctx.Trace.Reviews.Count);
        Assert.All(ctx.Trace.Reviews, review => Assert.Equal("uncertain", review.MustInclude[1].Finding));
        Assert.Empty(ctx.Trace.Repairs);
    }

    [Fact]
    public async Task CountsOfObjectsDoNotRequireAPopulationBalance()
    {
        var raw = ReviewForFirstPoint("""["一共五个箱子"]""").Replace("}]}",
            """},{"index":2,"basis":"direct","finding":"supported","reason":"原文有证据","evidence":["还剩四个活人"]}]}""");
        var llm = new ScriptedClient(raw);
        var plan = new ChapterContract { MustIncludePoints = ["一共五个箱子", "屋内还剩四个活人"] };
        var verdict = await new SemanticJudge(llm, NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(plan, "一共五个箱子。屋内还剩四个活人。", default);
        Assert.True(verdict.Passed);
        Assert.DoesNotContain("必须使用 basis=balance", Assert.Single(llm.Prompts));
    }

    [Theory]
    [InlineData("inferred", "推车", false)]
    [InlineData("method", "推车", true)]
    [InlineData("method", "骑车", false)]
    public async Task ClaimedMethodNeedsAnActionInItsEvidence(string basis, string action, bool pass)
    {
        var reply = ReviewForFirstPoint("""["她推车上坡"]""")
            .Replace("\"basis\":\"direct\"", $"\"basis\":\"{basis}\",\"action\":\"{action}\"");
        var judge = new SemanticJudge(new ScriptedClient(reply, reply), NullLogger<SemanticJudge>.Instance);
        var verdict = await judge.JudgeAsync(new ChapterContract { MustIncludePoints = ["推车上坡"] }, "她推车上坡。", default);
        Assert.Equal(pass, verdict.Passed);
        Assert.Equal(!pass, verdict.ReviewUnavailable);
    }

    [Theory]
    [InlineData("direct", "推车", "离开", false)]
    [InlineData("sequence", "推车", "离开", true)]
    [InlineData("sequence", "停车", "离开", false)]
    [InlineData("sequence", "离开", "推车", false)]
    [InlineData("sequence", "推车", "", false)]
    public async Task ConsecutiveActionsNeedTwoOrderedQuotes(string basis, string action, string then, bool pass)
    {
        var details = $$"""
            "basis":"{{basis}}","actor":"","steps":["推车","上坡"]
            """;
        var reply = ReviewForFirstPoint($$"""["{{action}}","上了坡","{{then}}"]""").Replace("\"basis\":\"direct\"", details);
        var llm = new ScriptedClient(reply, reply);
        var verdict = await new SemanticJudge(llm, NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(new ChapterContract { MustIncludePoints = ["推车上坡后离开"] },
                "他推车上了坡，停车锁好。他转身离开。", default);
        Assert.Equal(pass, verdict.Passed);
        Assert.Equal(!pass, verdict.ReviewUnavailable);
        Assert.Contains("第 1 项要核对连续动作", llm.Prompts.First());
        if (!pass) Assert.Contains("无法核验的要点编号为 1", llm.Prompts.Last());
    }

    [Theory]
    [InlineData("【逐字】推车上坡后离开")]
    [InlineData("他在午后离开")]
    [InlineData("之后离开")]
    public async Task LiteralAndTimeReferencesDoNotDemandSeparateActions(string point)
    {
        var prose = point.Replace("【逐字】", "");
        var client = new ScriptedClient(ReviewForFirstPoint($"[\"{prose}\"]"));
        var result = await new SemanticJudge(client, NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(new ChapterContract { MustIncludePoints = [point] }, prose, default);
        Assert.True(result.Passed);
        Assert.DoesNotContain("要核对连续动作", Assert.Single(client.Prompts));
    }

    [Theory]
    [InlineData("""["五人出发","甲离队","只剩四人"]""", "重复")]
    [InlineData("""["五人出发","乙离队","只剩四人"]""", "无法在原文定位")]
    [InlineData("""["五人出发","只剩四人"]""", "事件数与引文数量不符")]
    [InlineData("""["五人出发","甲离队。甲离队。","只剩四人，屋外两人"]""", "只包含一个明确的总数")]
    public async Task BalanceFailureIdentifiesTheInvalidEvidence(string evidence, string reason)
    {
        var raw = ReviewForFirstPoint(evidence).Replace("\"basis\":\"direct\"",
            """ "basis":"balance","scope":"alive_here","changes":["exit"] """);
        var judge = new SemanticJudge(new ScriptedClient(raw, raw), NullLogger<SemanticJudge>.Instance);
        var verdict = await judge.JudgeAsync(new ChapterContract { MustIncludePoints = ["屋内只剩四个活人"] },
            "五人出发。甲离队。甲离队。只剩四人，屋外两人。", default);
        Assert.True(verdict.ReviewUnavailable);
        Assert.Contains(reason, Assert.Single(verdict.MustIncludeChecks).Reason);
    }

    [Fact]
    public async Task ActionEvidenceMustCoverTheOriginalPlanEvenWhenTheResultMatches()
    {
        var raw = ReviewForFirstPoint("""["车到站了","他转身走了"]""").Replace("\"basis\":\"direct\"",
            """ "basis":"sequence","actor":"司机","steps":["到站"] """);
        const string point = "司机推车到站后离开";
        var judge = new SemanticJudge(new ScriptedClient(raw, raw), NullLogger<SemanticJudge>.Instance);
        var verdict = await judge.JudgeAsync(new ChapterContract { MustIncludePoints = [point] },
            "车到站了。他转身走了。", default);
        Assert.True(verdict.ReviewUnavailable);
        Assert.Contains("动作拆分与计划前半句不符", Assert.Single(verdict.MustIncludeChecks).Reason);
        Assert.Contains("「司机推车到站」", AuthorRequirement.ForWriter(point));
        Assert.DoesNotContain("实际动作", AuthorRequirement.ForWriter(AuthorRequirement.Exact + point));
    }

    [Theory]
    [InlineData("他还没说出第二个字", false)]
    [InlineData("那个好字刚到嘴边", true)]
    public async Task InterruptionRequiresEvidenceOfTheIntendedCue(string lead, bool pass)
    {
        var raw = ReviewForFirstPoint($$"""["{{lead}}","她先答了"]""");
        var judge = new SemanticJudge(new ScriptedClient(raw, raw), NullLogger<SemanticJudge>.Instance);
        var verdict = await judge.JudgeAsync(new ChapterContract { MustIncludePoints = ["她抢在“好”字前回答"] },
            lead + "，她先答了。", default);
        Assert.Equal(pass, verdict.Passed);
        Assert.Equal(!pass, verdict.ReviewUnavailable);
        Assert.Null(Assert.Single(verdict.MustIncludeChecks).LiteralMatched);
    }

    [Fact]
    public async Task MultipleExcerptsCanSupportOneActionBeforeDeparture()
    {
        var raw = ReviewForFirstPoint("""["他推着车","上了坡","转身离去"]""").Replace("\"basis\":\"direct\"",
            """ "basis":"sequence","actor":"他","steps":["推车上坡"] """);
        var judge = new SemanticJudge(new ScriptedClient(raw), NullLogger<SemanticJudge>.Instance);
        var verdict = await judge.JudgeAsync(new ChapterContract { MustIncludePoints = ["他推车上坡后离去"] },
            "他推着车，慢慢上了坡，转身离去。", default);
        Assert.True(verdict.Passed);
        Assert.Equal(3, Assert.Single(verdict.MustIncludeChecks).EvidenceExcerpts!.Count);
    }

    private static string ReviewForFirstPoint(string evidence) => $$"""
        {"scores":{"goal_adherence":0.9,"character_fidelity":0.9,"temporal_boundary":0.9,"continuity":0.9,"reveal_compliance":0.9},
         "must_include_checks":[{"index":1,"basis":"direct","finding":"supported","reason":"与原文一致","evidence":{{evidence}}}]}
        """;

    [Fact]
    public async Task ConfirmedMissingEventStillRequestsTextRepair()
    {
        var response = ReviewForFirstPoint("[]").Replace("\"finding\":\"supported\"", "\"finding\":\"missing\"", StringComparison.Ordinal);
        var client = new ScriptedClient(response);
        var judge = new SemanticJudge(client, NullLogger<SemanticJudge>.Instance);
        var context = new DraftPipelineContext
        {
            Contract = new ChapterContract { MustIncludePoints = ["交接布包"] },
            DraftText = "他锁好门，独自走向码头。",
        };

        Assert.True(await new SemanticJudgeStep(judge, NullLogger<SemanticJudgeStep>.Instance)
            .ExecuteAsync(context, CancellationToken.None));
        Assert.Equal(DraftState.Repairing, context.State);
        Assert.Single(client.Prompts);
        Assert.Contains("评审判定未落实", Assert.Single(context.ValidationIssues));
    }

    [Fact]
    public async Task CommitRefusesTheCandidateWhenThePreviouslyReadFinalTextChanges()
    {
        await using var db = NewDb();
        var previous = new Chapter { StoryProjectId = Guid.NewGuid(), StoryOutlineId = Guid.NewGuid(), Number = 1, FinalText = "夜里船尚未到。" };
        var chapter = new Chapter { StoryProjectId = previous.StoryProjectId, StoryOutlineId = previous.StoryOutlineId, Number = 2, DraftText = "既有草稿" };
        db.AddRange(previous, chapter);
        await db.SaveChangesAsync();
        var previousTextHash = ChapterStoryText.Fingerprint(previous.FinalText);
        previous.FinalText = "夜里船已经走了。";
        await db.SaveChangesAsync();
        var step = new CommitStep(new EfChapterRepository(db), NullLogger<CommitStep>.Instance);
        var context = new DraftPipelineContext
        {
            Contract = new ChapterContract
            {
                ProjectId = chapter.StoryProjectId, ChapterId = chapter.Id, OutlineId = chapter.StoryOutlineId,
                ContinuationSource = new(previous.Id, previous.StoryOutlineId, previous.Number, null, true, previousTextHash),
            },
            DraftText = "等待船到。",
            DraftValidated = true,
            Trace = new ChapterDraftTraceResponse { BuildVersion = "test" },
        };

        await new DraftPipeline([step], NullLogger<DraftPipeline>.Instance).RunAsync(context, CancellationToken.None);
        Assert.Equal("CHAPTER_CHANGED", context.FailureCode);
        Assert.Equal(new ChapterDraftStepTrace("Commit", "Failed", context.StepTimings["Commit"]),
            Assert.Single(context.Trace.Steps));
        Assert.True(context.RequiresReview);
        Assert.Equal("既有草稿", chapter.DraftText);
    }

    [Fact]
    public async Task WriterInputsAreSavedBeforeTheCallAndUnavailableReviewKeepsItsEvidence()
    {
        var llm = new ScriptedClient(RepairedDraft, "模型返回了无效 JSON", "复核仍返回无效 JSON");
        var judge = new SemanticJudge(llm, NullLogger<SemanticJudge>.Instance);
        var trace = new ChapterDraftTraceResponse { BuildVersion = "test" };
        var checkpoints = new List<(int SentCalls, bool WriterRequested, bool WriterResponded,
            string? RawReply, string? RawReplySha256, string? Draft, int Reviews)>();
        var context = new DraftPipelineContext
        {
            Contract = new ChapterContract { MustIncludePoints = ["观察影子"] },
            RenderedSystemPrompt = "按计划写作",
            RenderedUserPrompt = "写出观察影子的情节",
            Trace = trace,
            SaveTraceAsync = _ =>
            {
                checkpoints.Add((llm.Prompts.Count, trace.WriterRequested, trace.WriterResponded,
                    trace.OriginalWriterReply, trace.OriginalWriterReplySha256, trace.OriginalDraft, trace.Reviews.Count));
                return Task.CompletedTask;
            },
        };
        var pipeline = new DraftPipeline([
            new LlmGenerateStep(llm, NullLogger<LlmGenerateStep>.Instance),
            new SemanticJudgeStep(judge, NullLogger<SemanticJudgeStep>.Instance),
        ], NullLogger<DraftPipeline>.Instance);

        await pipeline.RunAsync(context, CancellationToken.None);

        var replyHash = ChapterIdentityPolicy.SHA(RepairedDraft);
        Assert.Collection(checkpoints,
            saved => Assert.Equal((0, true, false, null, null, null, 0), saved),
            saved => Assert.Equal((1, true, true, RepairedDraft, replyHash, null, 0), saved),
            saved => Assert.Equal((1, true, true, RepairedDraft, replyHash, RepairedDraft, 0), saved),
            saved => Assert.Equal((1, true, true, RepairedDraft, replyHash, RepairedDraft, 1), saved),
            saved => Assert.Equal((2, true, true, RepairedDraft, replyHash, RepairedDraft, 2), saved));
        Assert.True(trace.WriterResponded);
        Assert.Equal("VALIDATION_UNAVAILABLE", context.FailureCode);
        Assert.Equal(2, trace.Reviews.Count);
        Assert.All(trace.Reviews, review =>
        {
            Assert.Equal("Unavailable", review.Status);
            Assert.Null(review.OverallScore);
            Assert.Contains("无法解析", review.Evidence);
            Assert.Contains(RepairedDraft, review.UserPrompt);
        });
        Assert.Equal("Failed", trace.Steps[^1].Status);
    }

    [Fact]
    public async Task WriterDoesNotCallTheModelWhenTheInputSnapshotCannotBeSaved()
    {
        await using var db = NewDb();
        var tracker = new ChapterDraftTracker(db);
        var taskId = Guid.NewGuid();
        var llm = new ScriptedClient(RepairedDraft);
        var trace = new ChapterDraftTraceResponse { BuildVersion = "test" };
        var context = new DraftPipelineContext
        {
            RenderedSystemPrompt = "按计划写作",
            RenderedUserPrompt = "写出观察影子的情节",
            Trace = trace,
            SaveTraceAsync = ct => tracker.SaveTraceAsync(taskId, trace, ct),
        };
        var pipeline = new DraftPipeline([new LlmGenerateStep(llm, NullLogger<LlmGenerateStep>.Instance)],
            NullLogger<DraftPipeline>.Instance);

        await pipeline.RunAsync(context, CancellationToken.None);

        Assert.Equal("TRACE_SAVE_FAILED", context.FailureCode);
        Assert.False(trace.WriterRequested);
        Assert.Empty(llm.Prompts);
    }

    [Fact]
    public async Task TraceHistoryKeepsEarlierRunsAndScopesThemToTheRequestedChapter()
    {
        await using var db = NewDb();
        var projectId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();
        var earlier = new BackgroundTaskRecord
        {
            StoryProjectId = projectId, ChapterId = chapterId, Status = BackgroundTaskStatus.Failed,
            TaskType = BackgroundTaskType.ChapterDraftGeneration, CreatedAt = DateTime.UtcNow.AddMinutes(-10),
            TraceWarning = "执行中断",
        };
        var latest = new BackgroundTaskRecord
        {
            StoryProjectId = projectId, ChapterId = chapterId, Status = BackgroundTaskStatus.Completed,
            TaskType = BackgroundTaskType.ChapterDraftGeneration,
        };
        db.AddRange(earlier, latest, new ChapterDraftTrace
        {
            TaskId = earlier.Id,
            Payload = """{"buildVersion":"old-revision","originalDraft":"初稿仍然可查"}""",
        });
        db.AddRange(Enumerable.Range(1, 15).Select(index => new BackgroundTaskRecord
        {
            StoryProjectId = projectId, ChapterId = chapterId, Status = BackgroundTaskStatus.Failed,
            TaskType = BackgroundTaskType.ChapterDraftGeneration, CreatedAt = earlier.CreatedAt.AddSeconds(index),
        }));
        await db.SaveChangesAsync();

        var tracker = new ChapterDraftTracker(db);
        var ct = CancellationToken.None;
        var firstPage = await tracker.ListRunsAsync(projectId, chapterId, 0, ct);
        Assert.Equal(latest.Id, firstPage.Runs[0].Id);
        Assert.Equal(15, firstPage.Runs.Count);
        Assert.Equal(15, firstPage.OlderOffset);
        var olderPage = await tracker.ListRunsAsync(projectId, chapterId, firstPage.OlderOffset!.Value, ct);
        Assert.Equal(earlier.Id, olderPage.Runs[^1].Id);
        Assert.Equal(0, olderPage.NewerOffset);
        Assert.Null(olderPage.OlderOffset);
        var original = Assert.IsType<ChapterDraftTraceDetails>(await tracker.ReadTraceAsync(projectId, chapterId, earlier.Id, ct));
        Assert.Equal("初稿仍然可查", original.Trace?.OriginalDraft);
        Assert.Equal("Failed", original.Task.Status);
        Assert.Equal("执行中断", original.Task.TraceWarning);
        Assert.Null((await tracker.ReadTraceAsync(projectId, chapterId, latest.Id, ct))?.Trace);
        Assert.Null(await tracker.ReadTraceAsync(Guid.NewGuid(), chapterId, earlier.Id, ct));
        Assert.Null(await tracker.ReadTraceAsync(projectId, Guid.NewGuid(), earlier.Id, ct));
    }

    [Fact]
    public async Task AutomaticCanonExtractionCannotRewriteOrUnlockAnAuthorLockedFact()
    {
        await using var db = NewDb();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var outline = new StoryOutline { StoryProjectId = Guid.NewGuid() };
        var chapter = new Chapter
        {
            StoryProjectId = outline.StoryProjectId, StoryOutlineId = outline.Id, Number = 2,
            FinalText = "船驶入雾中，村民始终等不到信。",
            DraftText = "旧草稿说船沉了。",
        };
        var fact = new CanonFact
        {
            StoryProjectId = outline.StoryProjectId, StoryOutlineId = outline.Id,
            FactKey = "离村历史", FactType = "WorldState", FactValue = "随队离村", IsLocked = true,
        };
        db.AddRange(outline, chapter, fact);
        await db.SaveChangesAsync();

        var runner = new ScriptedAgentRunner("""
            {
              "newFacts":[{"factType":"WorldState","factKey":"离村历史","factValue":"搭货船沉没","isLocked":false}],
              "invalidations":[{"factKey":"离村历史","reason":"传言"}]
            }
            """);
        var job = new CanonFactExtractionJob(
            runner, new EfChapterRepository(db), new EfCanonFactRepository(db), new EfCharacterRepository(db),
            new AgentSuggestionAppService(new EfAgentSuggestionRepository(db), []), new SilentProgressNotifier(),
            null!, db, new FeatureFlagService(db, cache), new StubBackgroundJobs(),
            NullLogger<CanonFactExtractionJob>.Instance);

        Assert.True(await job.ExecuteAsync(chapter.StoryProjectId, chapter.Id, userId: null));
        var stored = await db.CanonFacts.AsNoTracking().SingleAsync();
        Assert.Equal("随队离村", stored.FactValue);
        Assert.True(stored.IsLocked);
        Assert.Null(stored.InvalidatedByChapterId);
        Assert.Contains(chapter.FinalText, runner.Prompt);
        Assert.DoesNotContain(chapter.DraftText, runner.Prompt);
    }

    [Theory]
    [InlineData("【章末逐字】最后只剩八个活人。", "最后只剩八个人。", false)]
    [InlineData("【章末逐字】最后只剩八个活人。", "最后只剩八个活人。雨停了。", false)]
    [InlineData("【章末逐字】最后只剩八个活人。", "最后只剩八个活人。\r\n", true)]
    [InlineData("【逐字】问过了，没见过。", "问过了，他说，没见过。", false)]
    [InlineData("【逐字】问过了，没见过。", "问过了，没见过。雨没停。", true)]
    [InlineData("【逐字】九人全在厅内", "门外数了数，算上自己共有九人。", false)]
    [InlineData("【逐字】九人全在厅内", "九人全在厅内，门外落着雨。", true)]
    [InlineData("【逐字】撑船", "他修好了船板，船靠岸了。", false)]
    [InlineData("撑船靠岸", "他拿篙点住河底，把小船送向岸边。", true)]
    [InlineData("结尾交代人数", "还剩八个人。", true)]
    public async Task ExplicitRequirementsOverridePlausibleButInsufficientQuotes(string point, string draft, bool pass)
    {
        var evidence = System.Text.Json.JsonSerializer.Serialize(new[] { draft.Trim() });
        var client = new ScriptedClient(ReviewForFirstPoint(evidence));
        var trace = new ChapterDraftTraceResponse { BuildVersion = "test" };
        var verdict = await new SemanticJudge(client, NullLogger<SemanticJudge>.Instance).JudgeAsync(
            new ChapterContract { MustIncludePoints = [point] }, draft, default, draftContext: new() { Trace = trace });
        Assert.Equal(pass, verdict.Passed);
        Assert.False(verdict.ReviewUnavailable);
        Assert.Equal(0.9, verdict.OverallScore, 5);
        var review = Assert.Single(trace.Reviews);
        Assert.Equal(ChapterStoryText.Fingerprint(draft), review.TextHash);
        Assert.True(Assert.Single(review.MustInclude).Met);
        if (!pass)
        {
            Assert.Contains("author_literal", verdict.BlockingDimensions);
            Assert.Contains(review.ProgramChecks!, reason => reason.Contains("作者要求"));
        }
        Assert.Single(client.Prompts);
    }

    [Fact]
    public async Task ContradictoryChecksCannotCherryPickAPassingQuote()
    {
        var raw = ReviewForFirstPoint("""["灯亮"]""").Replace("}]}", "},{\"index\":1,\"finding\":\"missing\"}]}");
        var trace = new ChapterDraftTraceResponse { BuildVersion = "duplicate" };
        var verdict = await new SemanticJudge(new ScriptedClient(raw, raw), NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(new ChapterContract { MustIncludePoints = ["灯亮"] }, "灯亮", default, draftContext: new() { Trace = trace });
        Assert.False(verdict.Passed);
        Assert.True(verdict.ReviewUnavailable);
        Assert.Equal(2, trace.Reviews.Count);
        Assert.Equal(trace.Reviews[0].TextHash, trace.Reviews[1].TextHash);
        Assert.Equal(2, trace.Reviews[1].Attempt);
    }

    [Fact]
    public async Task AFailedTaskCannotSupplyACandidateToAnotherTask()
    {
        var task = new BackgroundTaskRecord { ChapterId = Guid.NewGuid(), Status = BackgroundTaskStatus.Completed };
        Assert.Null(ChapterDraftTracker.ToResponse(task).ReviewTaskId);
        await using var db = NewDb();
        var tracker = new ChapterDraftTracker(db);
        var project = Guid.NewGuid();
        var chapter = new Chapter { StoryProjectId = project, DraftText = "同一篇正文" };
        chapter.LastDraftTaskId = Guid.NewGuid();
        var hash = ChapterStoryText.Fingerprint(chapter.DraftText);
        var origin = new DraftOrigin(project, chapter.Id, chapter.LastDraftTaskId.Value, chapter.StoryOutlineId, chapter.Number, hash);
        Assert.True(origin.Matches(chapter, true));
        Assert.False((origin with { TaskId = Guid.NewGuid() }).Matches(chapter, false));
        var character = Guid.NewGuid();
        db.AddRange(chapter,
            new AgentSuggestion { StoryProjectId = project, Category = "CharacterConsistency", TargetEntityId = character,
                SourceChapterId = chapter.Id, SourceDraftTaskId = chapter.LastDraftTaskId, SourceTextHash = hash },
            new AgentSuggestion { StoryProjectId = project, Category = "StyleConsistency", TargetEntityId = chapter.Id,
                SourceChapterId = chapter.Id, SourceDraftTaskId = Guid.NewGuid(), SourceTextHash = hash },
            new AgentSuggestion { StoryProjectId = project, Category = "StyleConsistency", TargetEntityId = chapter.Id });
        await db.SaveChangesAsync();
        var checks = await tracker.ReadChecksAsync(project, chapter.Id, default);
        Assert.Equal(2, checks.Count);
        Assert.Equal(character, Assert.Single(checks.Where(r => r.SourceDraftTaskId.HasValue)).TargetEntityId);
        chapter.FinalText = "作者另写的定稿";
        Assert.False(origin.Matches(chapter, true));
        chapter.DraftText = "手工修改";
        Assert.False(origin.Matches(chapter, false));
        await db.SaveChangesAsync();
        Assert.Null(Assert.Single(await tracker.ReadChecksAsync(project, chapter.Id, default)).SourceDraftTaskId);
    }

    [Fact]
    public async Task StatusFilterIsAppliedBeforePagination()
    {
        await using var db = NewDb();
        var project = Guid.NewGuid();
        var chapter = Guid.NewGuid();
        db.AddRange(Enumerable.Range(0, 18).Select(n => new BackgroundTaskRecord
        {
            StoryProjectId = project, ChapterId = chapter, TaskType = BackgroundTaskType.ChapterDraftGeneration,
            Status = n < 16 ? BackgroundTaskStatus.Failed : BackgroundTaskStatus.Completed,
            CreatedAt = DateTime.UtcNow.AddMinutes(n)
        }));
        await db.SaveChangesAsync();
        var tracker = new ChapterDraftTracker(db);
        var page = await tracker.ListRunsAsync(project, chapter, 0, default, BackgroundTaskStatus.Failed);
        Assert.Equal(15, page.Runs.Count);
        Assert.All(page.Runs, r => Assert.Equal("Failed", r.Status));
        var last = await tracker.ListRunsAsync(project, chapter, page.OlderOffset!.Value, default, BackgroundTaskStatus.Failed);
        Assert.Single(last.Runs);
        Assert.Empty(last.Runs.Select(r => r.Id).Intersect(page.Runs.Select(r => r.Id)));
        Assert.Null(last.OlderOffset);
        Assert.Equal(0, last.NewerOffset);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EvidenceRetryCannotEraseLocatedContradiction(bool invalidRetry)
    {
        const string draft = "阿照合上箱盖。阿岑走出内院。";
        const string initial = """
            {"scores":{"goal_adherence":0.9,"character_fidelity":0.9,"temporal_boundary":0.9,"continuity":0.9,"reveal_compliance":0.9},
             "must_include_checks":[
               {"index":1,"finding":"contradicted","evidence":["阿照合上箱盖"],"reason":"动作主体不同"},
               {"index":2,"basis":"direct","finding":"supported","evidence":["不存在的引文"],"reason":"离开"}]}
            """;
        const string retry = """
            {"scores":{"goal_adherence":1,"character_fidelity":1,"temporal_boundary":1,"continuity":1,"reveal_compliance":1},
             "must_include_checks":[
               {"index":1,"basis":"direct","finding":"supported","evidence":["阿照合上箱盖"],"reason":"改判"},
               {"index":2,"basis":"direct","finding":"supported","evidence":["阿岑走出内院"],"reason":"方向一致"}]}
            """;
        var client = new ScriptedClient(initial, invalidRetry ? "broken" : retry);
        var judge = new SemanticJudge(client, NullLogger<SemanticJudge>.Instance);
        var context = new DraftPipelineContext
        {
            Contract = new ChapterContract { MustIncludePoints = ["阿岑合上箱盖", "阿岑走出内院"] },
            DraftText = draft, Trace = new ChapterDraftTraceResponse { BuildVersion = "test" }
        };
        var verdict = await judge.JudgeAsync(context.Contract, draft, default, null, context);
        Assert.False(verdict.Passed);
        Assert.Equal(invalidRetry, verdict.ReviewUnavailable);
        Assert.Equal(0.9, verdict.OverallScore, 5);
        Assert.Equal("contradicted", verdict.MustIncludeChecks[0].Finding);
        Assert.Equal(!invalidRetry, verdict.MustIncludeChecks[1].EvidenceFound);
        Assert.Equal(2, client.Prompts.Count);
        Assert.Contains("要点编号为 2", client.Prompts[1]);
        Assert.Equal(context.Trace.Reviews[0].TextHash, context.Trace.Reviews[1].TextHash);
    }

    private static MuseSpaceDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<MuseSpaceDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new DraftTestDbContext(options);
    }

    private sealed class DraftTestDbContext(DbContextOptions<MuseSpaceDbContext> options)
        : MuseSpaceDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<NovelChunkEmbedding>().Ignore(e => e.Embedding);
        }
    }

    [Fact]
    public async Task ContradictionNeedsEvidenceAndAmbiguityCannotAuthorizeARewrite()
    {
        var raw = ReviewForFirstPoint("""["已经到了岸边"]""")
            .Replace("supported", "contradicted");
        var contract = new ChapterContract { MustIncludePoints = ["船未靠岸"] };
        var judge = new SemanticJudge(new ScriptedClient(raw, raw, raw), NullLogger<SemanticJudge>.Instance);
        var verified = await judge.JudgeAsync(contract, "已经到了岸边。", default);
        Assert.False(verified.Passed);
        Assert.False(verified.ReviewUnavailable);
        Assert.Equal("contradicted", Assert.Single(verified.MustIncludeChecks).Finding);
        var unverifiable = await judge.JudgeAsync(contract, "他们等着。", default);
        Assert.True(unverifiable.ReviewUnavailable);
        Assert.False(unverifiable.Passed);
    }

    [Theory]
    [InlineData("她开窗。风吹进来。", true)]
    [InlineData("风吹进来。她开窗。", false)]
    public async Task OnlyExplicitCausalPairsRequireOrder(string draft, bool valid)
    {
        var raw = ReviewForFirstPoint("""["风吹进来","她开窗"]""")
            .Replace("\"index\":1", """ "index":1,"cause":"她开窗","effect":"风吹进来" """);
        var judge = new SemanticJudge(new ScriptedClient(raw, raw), NullLogger<SemanticJudge>.Instance);
        var result = await judge.JudgeAsync(new ChapterContract { MustIncludePoints = ["开窗使风吹进来"] }, draft, default);
        Assert.Equal(valid, result.Passed);
        Assert.Equal(!valid, result.ReviewUnavailable);
    }

    [Theory]
    [InlineData("两名老师，三名学生，加上自己共五人。", "2,3,1", 5, true, false)]
    [InlineData("两名老师，三名学生，加上自己共六人。", "2,3,1", 6, true, true)]
    [InlineData("十二张红纸，十张白纸，共二十张。", "12,10", 20, true, false)]
    [InlineData("三名旅客，两名学生，共三人。", "3,2", 3, false, true)]
    [InlineData("两名老师，三名学生，共五人。", "2,4", 5, true, true)]
    public async Task ArithmeticRequiresMatchingSourceNumbersAndDisjointGroups(string quote, string parts, int total, bool disjoint, bool pass)
    {
        var counts = $$""" "counts":[{"quote":"{{quote}}","parts":[{{parts}}],"total":{{total}},"disjoint":{{(disjoint ? "true" : "false")}}}], """;
        var raw = Accepted.Insert(1, counts);
        var judge = new SemanticJudge(new ScriptedClient(raw), NullLogger<SemanticJudge>.Instance);
        var verdict = await judge.JudgeAsync(new ChapterContract(), quote, default);
        Assert.Equal(pass, verdict.Passed);
        Assert.Equal(!pass, verdict.BlockingDimensions.Contains("quantity"));
        Assert.Equal(0.9, verdict.OverallScore, 5);
    }

    [Fact]
    public void AtomicRepairLeavesUntouchedTextByteForByteAndRejectsUnusableEdits()
    {
        const string source = "开场。\r\n雨点声。开窗。雨点声。\n关灯。收尾。";
        const string patch = """{"edits":[{"before":"关灯","after":"开灯"},{"before":"开窗","after":"关窗"}]}""";
        Assert.Equal("开场。\r\n雨点声。关窗。雨点声。\n开灯。收尾。", DraftRepairPatch.Apply(source, patch).Text);
        foreach (var invalid in new[]
        {
            patch.Replace("开窗", "雨点声"), patch.Replace("开窗", "不存在"),
            patch.Replace("开窗", "关灯。收尾"), patch.Replace("开灯", new string('灯', 200)),
            source, "{}", """{"edits":[]}""", patch.Replace("开灯", "关灯")
        })
        {
            var failed = DraftRepairPatch.Apply(source, invalid);
            Assert.Null(failed.Text);
            Assert.NotNull(failed.Error);
        }
    }

    [Fact]
    public async Task FailedPatchDoesNotReplaceOrReviewTheOriginal()
    {
        var model = new ScriptedClient("直接重写的正文");
        var context = new DraftPipelineContext
        {
            Contract = new ChapterContract(), DraftText = "原稿保留。", State = DraftState.Repairing,
            Trace = new ChapterDraftTraceResponse { BuildVersion = "fixture" }
        };
        var step = new TargetedRepairStep(model, new SemanticJudge(model, NullLogger<SemanticJudge>.Instance),
            NullLogger<TargetedRepairStep>.Instance);
        Assert.False(await step.ExecuteAsync(context, default));
        Assert.True(context.ShouldAbort);
        Assert.Equal("原稿保留。", context.DraftText);
        var repair = Assert.Single(context.Trace.Repairs);
        Assert.Equal(ChapterStoryText.Fingerprint("原稿保留。"), repair.SourceTextHash);
        Assert.Null(repair.Output);
        Assert.NotNull(repair.Error);
        Assert.Empty(context.Trace.Reviews);
    }

    [Fact]
    public async Task RestoreOnlyUnambiguousQuotationMarksWithoutRelaxingAuthorLiterals()
    {
        const string draft = "她说：“再见。”";
        var reply = ReviewForFirstPoint("""["\"再见。\""]""");
        var judge = new SemanticJudge(new ScriptedClient(reply, reply, reply), NullLogger<SemanticJudge>.Instance);
        var exact = new ChapterContract { MustIncludePoints = ["【逐字】\"再见。\""] };
        var verdict = await judge.JudgeAsync(exact, draft, default);
        var point = Assert.Single(verdict.MustIncludeChecks);
        Assert.True(point.EvidenceFound);
        Assert.True(point.QuotesRestored);
        Assert.Equal("“再见。”", point.Evidence);
        Assert.False(point.LiteralMatched);
        Assert.False(verdict.Passed);
        var ambiguous = await judge.JudgeAsync(exact, draft + draft, default);
        Assert.True(ambiguous.ReviewUnavailable);
        Assert.False(Assert.Single(ambiguous.MustIncludeChecks).QuotesRestored);
    }

    [Fact]
    public void RepairRejectsMalformedJoinsAndDuplicatedNarration()
    {
        const string original = "他回过头，雨停了。";
        var bad = DraftRepairPatch.Apply(original, """{"edits":[{"before":"他回过头","after":"他看见窗外。"}]}""");
        Assert.Null(bad.Text);
        const string sentence = "老旧的渡船沉入了河心，暮色顺着两岸的石阶爬了上来。";
        var patch = System.Text.Json.JsonSerializer.Serialize(new { edits = new[] { new { before = "雨停。", after = sentence } } });
        Assert.Null(DraftRepairPatch.Apply("雨停。\n\n" + sentence, patch).Text);
    }

    private sealed class ScriptedClient(params string[] responses) : ILlmClient
    {
        private readonly Queue<string> _responses = new(responses);
        public List<string> Prompts { get; } = [];

        public Task<LlmChatResult> ChatAsync(
            string systemPrompt, string userPrompt, CancellationToken cancellationToken = default)
        {
            Prompts.Add(userPrompt);
            return Task.FromResult(new LlmChatResult { Content = _responses.Dequeue() });
        }

        public IAsyncEnumerable<string> ChatWithHistoryStreamAsync(
            string systemPrompt, IReadOnlyList<LlmHistoryMessage> history, string userMessage,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class ScriptedAgentRunner(string output) : IAgentRunner
    {
        public string Prompt { get; private set; } = string.Empty;

        public Task<AgentRunResult> RunAsync(string agentName, string userInput, AgentRunContext context,
            CancellationToken cancellationToken = default)
        {
            Prompt = userInput;
            return Task.FromResult(new AgentRunResult { Success = true, Output = output });
        }
    }

    private sealed class SilentProgressNotifier : IAgentProgressNotifier
    {
        public Task NotifyStartedAsync(Guid projectId, string taskType, AgentProgressDetails? details = null,
            CancellationToken ct = default) => Task.CompletedTask;
        public Task NotifyGeneratingAsync(Guid projectId, string taskType, AgentProgressDetails? details = null,
            CancellationToken ct = default) => Task.CompletedTask;
        public Task NotifyDoneAsync(Guid projectId, string taskType, string summary, AgentProgressDetails? details = null,
            CancellationToken ct = default) => Task.CompletedTask;
        public Task NotifyFailedAsync(Guid projectId, string taskType, string error, AgentProgressDetails? details = null,
            CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubBackgroundJobs : IBackgroundJobClient
    {
        public string Create(Job job, IState state) => "test-job";
        public bool ChangeState(string jobId, IState state, string expectedState) => true;
    }
}
