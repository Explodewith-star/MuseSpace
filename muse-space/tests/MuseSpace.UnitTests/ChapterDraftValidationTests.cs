using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Drafting.Steps;
using MuseSpace.Infrastructure.Jobs.Internal;
using MuseSpace.Infrastructure.Persistence;
using MuseSpace.Infrastructure.Persistence.Entities;
using MuseSpace.Infrastructure.Persistence.Repositories;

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
}
