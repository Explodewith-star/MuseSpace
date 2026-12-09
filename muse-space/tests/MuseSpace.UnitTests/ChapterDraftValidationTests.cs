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

public sealed class ChapterDraftValidationTests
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
            PrematureDraft, Rejected,
            RepairedDraft, secondRepairPasses ? Accepted : Rejected,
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
        };

        await pipeline.RunAsync(context, CancellationToken.None);

        Assert.Equal(2, context.RepairRounds);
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
        db.AddRange(project, outline, previous,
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

        var llm = new ScriptedClient(Accepted);
        var verdict = await new SemanticJudge(llm, NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(context.Contract, "周老八挑起扁担，因为怕别人抢走儿子的木牌。", ct, context.ReviewContext);
        Assert.False(verdict.Passed);
        Assert.Contains(verdict.Scores, score => score.DimensionName == "must_include_points" && score.IsBlocker);
        Assert.Contains("祠堂刚死了一个人", Assert.Single(llm.Prompts));
        Assert.Contains("第一次借力损失体温", verdict.ViolationEvidence);
        Assert.DoesNotContain("旧稿中的货船", llm.Prompts[0]);
    }

    [Fact]
    public async Task ContinuityAndMustHitEvidenceAreIndependentOfHighScoresInOtherDimensions()
    {
        const string draft = "老人读出了灵位上自己的名字，忽然向沈默扑来。";
        const string accepted = """
            {"scores":{"goal_adherence":0.9,"character_fidelity":0.9,"temporal_boundary":0.9,"continuity":0.9,"reveal_compliance":0.9},
             "must_include_checks":[{"index":1,"met":true,"evidence":"老人读出了灵位上自己的名字"}]}
            """;
        var discontinuous = accepted.Replace("\"continuity\":0.9", "\"continuity\":0.2", StringComparison.Ordinal);
        var unsupported = accepted.Replace("老人读出了灵位上自己的名字", "木牌上写着儿子的名字", StringComparison.Ordinal);
        var judge = new SemanticJudge(new ScriptedClient(discontinuous, unsupported, accepted), NullLogger<SemanticJudge>.Instance);
        var contract = new ChapterContract
        {
            MustIncludePoints = ["老人认出自己的灵位"],
            ContinuationSource = new(Guid.NewGuid(), Guid.NewGuid(), 1, "前章", true, "source"),
        };
        var ct = CancellationToken.None;

        var brokenOpening = await judge.JudgeAsync(contract, draft, ct, "前章停在祠堂对门。");
        Assert.False(brokenOpening.Passed);
        Assert.Contains(brokenOpening.Scores, score => score.DimensionName == "continuity" && score.IsBlocker);
        Assert.False((await judge.JudgeAsync(contract, draft, ct)).Passed);
        Assert.True((await judge.JudgeAsync(contract, draft, ct)).Passed);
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
        };

        Assert.False(await step.ExecuteAsync(context, CancellationToken.None));
        Assert.Equal("CHAPTER_CHANGED", context.FailureCode);
        Assert.True(context.RequiresReview);
        Assert.Equal("既有草稿", chapter.DraftText);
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
