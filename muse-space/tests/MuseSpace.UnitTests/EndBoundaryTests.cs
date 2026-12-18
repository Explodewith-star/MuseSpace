using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Drafting.Steps;

namespace MuseSpace.UnitTests;

public sealed class EndBoundaryTests
{
    private const string Goal = "小林把新的到港时刻写上值班板";
    private const string Anchor = "小林划掉旧时刻，在值班板上写了十点二十。";
    private const string StaticTail = "板角有一点未干的墨光。";
    private const string Extra = "同事进来核对交接事项。两人约好夜班换岗，同事夹起记录本出门。";
    private const string LaterEvent = "同事进来核对交接事项。";
    private static readonly Dictionary<string, double> High = new()
    {
        ["goal_adherence"] = .97, ["character_fidelity"] = .97, ["temporal_boundary"] = .97,
        ["continuity"] = .97, ["reveal_compliance"] = .97
    };

    [Theory]
    [InlineData("")]
    [InlineData(StaticTail)]
    public async Task AllowsLastActionAndStaticTailWithSemanticParaphrase(string tail)
    {
        var (context, fake, commit) = await Run(Anchor + " \n" + tail, Judgment("ends", Anchor, tail, ""));
        Assert.True(context.DraftValidated);
        Assert.True(commit);
        Assert.Null(context.FailureCode);
        var trace = Assert.Single(context.Trace!.Reviews);
        Assert.Equal(.97, trace.OverallScore!.Value, 6);
        Assert.True(Assert.Single(trace.MustInclude).EvidenceFound);
        Assert.Contains("最后的实质情节动作", fake.UserPrompt);
        Assert.Equal(1, fake.Calls);
    }

    [Fact]
    public async Task SameHighOrdinaryScoresCannotOverrideLocatedLaterScene()
    {
        var (context, fake, commit) = await Run(Anchor + "\n\n" + Extra, Judgment("next_event", Anchor, "", LaterEvent));
        Assert.Equal("END_BOUNDARY", context.FailureCode);
        Assert.True(context.RequiresReview);
        Assert.False(context.DraftValidated);
        Assert.False(commit);
        Assert.Equal(1, fake.Calls);
        Assert.Equal(0, context.RepairRounds);
        Assert.Contains(Anchor, context.AbortReason);
        Assert.Contains(LaterEvent, context.AbortReason);
        var trace = Assert.Single(context.Trace!.Reviews);
        Assert.Equal(.97, trace.OverallScore!.Value, 6);
        Assert.Equal("Rejected", trace.Status);
        Assert.Contains(trace.Scores, v => v.Dimension == "END_BOUNDARY" && v.Blocking);
    }

    [Theory]
    [InlineData("ends", "", "", false)]                         // Omitted almost all of the draft tail.
    [InlineData("next_event", "", "虚构引文。", false)]          // Located boundary, fabricated later evidence.
    [InlineData("uncertain", Extra, "", false)]                 // Explicit uncertainty; no second LLM call.
    [InlineData("ends", Extra, "", true)]                       // Same author action quote appears twice.
    [InlineData("supported", "", "", false)]                   // Ordinary point verdict is not boundary evidence.
    public async Task AmbiguousEvidenceIsHeldWithoutAutoRewrite(string finding,string tail,string ev,bool duplicate)
    {
        var (context, fake, commit) = await Run((duplicate ? Anchor + "\n" : "") + Anchor + "\n\n" + Extra,
            Judgment(finding, Anchor, tail, ev));
        Assert.Equal("END_BOUNDARY_UNVERIFIED", context.FailureCode);
        Assert.True(context.RequiresReview);
        Assert.False(context.DraftValidated);
        Assert.False(commit);
        Assert.Equal(0, context.RepairRounds);
        Assert.Equal(1, fake.Calls);
        Assert.Equal("Unavailable", Assert.Single(context.Trace!.Reviews).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateRootListOrIndexCannotBuryAnEndingFinding(bool duplicateRoot)
    {
        var green = Judgment("ends", Anchor, Extra, "");
        var red = Judgment("next_event", Anchor, "", LaterEvent);
        using var doc = JsonDocument.Parse(red);
        var duplicate = duplicateRoot
            ? $"{{\"must_include_checks\":{doc.RootElement.GetProperty("must_include_checks").GetRawText()},{green[1..]}"
            : green.Replace("\"index\":1,", "\"index\":2,\"index\":1,", StringComparison.Ordinal);
        var (context, fake, commit) = await Run(Anchor + "\n" + Extra, duplicate);
        Assert.Equal("END_BOUNDARY_UNVERIFIED", context.FailureCode);
        Assert.False(commit);
        Assert.Equal(1, fake.Calls);
        Assert.Equal(.97, Assert.Single(context.Trace!.Reviews).OverallScore!.Value, 6);
        Assert.Contains("重复", context.AbortReason);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("{\"scores\":{\"goal_adherence\":0.97}}")]
    public async Task MissingWholeReviewIsHeldWithoutOptionalRetry(string bad)
    {
        var (context, fake, commit) = await Run(Anchor, bad);
        Assert.Equal("END_BOUNDARY_UNVERIFIED", context.FailureCode);
        Assert.False(commit);
        Assert.Equal(1, fake.Calls);
        Assert.Empty(context.ValidationScores);
        Assert.Equal("Unavailable", Assert.Single(context.Trace!.Reviews).Status);
    }

    [Fact]
    public async Task PlainGoalsAndUnrelatedPointsStayOnExistingRules()
    {
        var (context, fake, commit) = await Run(Anchor + Extra, JsonSerializer.Serialize(new { scores=High }), explicitEnd: false);
        Assert.True(context.DraftValidated);
        Assert.True(commit);
        Assert.Null(context.FailureCode);
        Assert.DoesNotContain("basis=end_boundary", fake.UserPrompt);
    }

    [Fact]
    public async Task ExistingChapterEndLiteralStillRequiresFullExactSuffix()
    {
        var exact = "【章末逐字】" + Anchor;
        var response = JsonSerializer.Serialize(new
        {
            scores = High, must_include_checks = new[] { new { index = 1, basis = "direct", finding = "supported",
                reason = "引用指定句。", evidence = new[] { Anchor } } }
        });
        var (context, _, commit) = await Run(Anchor + StaticTail, response, explicitEnd: false, literal: exact);
        Assert.False(context.DraftValidated);
        Assert.NotEqual("END_BOUNDARY", context.FailureCode);
        Assert.False(commit);
        Assert.False(Assert.Single(context.Trace!.Reviews[0].MustInclude).LiteralMatched);
    }

    [Fact]
    public void ContractKeepsExplicitOptInAndRejectsAmbiguousEndingRules()
    {
        var chapter = new Chapter { Number = 1, Goal = Goal, MustIncludePoints = [AuthorRequirement.SemanticEnding + Goal] };
        var outline = new StoryOutline();
        var contract = ContractBuilder.Build(Guid.NewGuid(), chapter, outline, [chapter], null);
        Assert.Empty(ContractBuilder.Validate(contract));
        Assert.Contains("最后一个有情节推进的动作", AuthorRequirement.ForWriter(contract.MustIncludePoints[0]));
        chapter.MustIncludePoints.Add("【章末逐字】" + Anchor);
        Assert.Contains(ContractBuilder.Validate(ContractBuilder.Build(Guid.NewGuid(), chapter, outline, [chapter], null)),
            error => error.Contains("只可设置一条"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherRepairCannotAppendLaterEventsOrRewriteTwice(bool malformedReview)
    {
        var lead = string.Concat(Enumerable.Repeat("停船之前六码头旧值守灯一直亮着，旧船期和风速均有人核对。", 6));
        var source = lead + Anchor;
        var otherDefect = new Dictionary<string,double>(High) { ["goal_adherence"] = .6 };
        var patch = JsonSerializer.Serialize(new { edits = new[] { new { before = Anchor, after = Anchor + Extra } } });
        var reviewer = new FakeReviewer(Judgment("ends", Anchor, "", "", otherDefect), patch,
            malformedReview ? "{" : Judgment("next_event", Anchor, "", LaterEvent));
        var context = new DraftPipelineContext
        {
            Contract = new ChapterContract { ChapterNumber = 1, SceneGoal = Goal, MustIncludePoints = [AuthorRequirement.SemanticEnding + Goal] },
            DraftText = source, DraftSummary = "修订前摘要", MaxRepairRounds = 2,
            Trace = new ChapterDraftTraceResponse { BuildVersion = "synthetic-ending-repair" }
        };
        var judge = new SemanticJudge(reviewer, NullLogger<SemanticJudge>.Instance);
        var sentinel = new ReachedCommit();
        var pipeline = new DraftPipeline([new SemanticJudgeStep(judge, NullLogger<SemanticJudgeStep>.Instance),
            new TargetedRepairStep(reviewer,judge,NullLogger<TargetedRepairStep>.Instance), sentinel],
            NullLogger<DraftPipeline>.Instance);
        await pipeline.RunAsync(context, CancellationToken.None);
        Assert.Equal(malformedReview ? "END_BOUNDARY_UNVERIFIED" : "END_BOUNDARY", context.FailureCode);
        Assert.Equal(source, context.DraftText);
        Assert.Equal("修订前摘要", context.DraftSummary);
        Assert.Equal(3, reviewer.Calls);
        Assert.Equal(1, context.RepairRounds);
        Assert.False(sentinel.Reached);
        Assert.Contains(Extra, Assert.Single(context.Trace.Repairs).Output);
    }

    private static string Judgment(string finding,string anchor,string tail,string ev,Dictionary<string,double>? scores=null) =>
        JsonSerializer.Serialize(new { scores=scores ?? High, must_include_checks=new[] { new { index=1, basis="end_boundary",
            finding, ending_quote=anchor, tail, event_quote=ev, reason="按当前章节全文核对末次动作与后文。" } } });

    private static async Task<(DraftPipelineContext Context, FakeReviewer Fake, bool Commit)> Run(
        string text, string judgment, bool explicitEnd=true,string? literal=null)
    {
        var reviewer = new FakeReviewer(judgment);
        var context = new DraftPipelineContext
        {
            Contract = new ChapterContract
            {
                ChapterNumber = 1, SceneGoal = "本章到小林更新值班板上的到港时刻即止。",
                MustIncludePoints = explicitEnd ? [AuthorRequirement.SemanticEnding + Goal] : literal is null ? [] : [literal]
            },
            DraftText = text,
            MaxRepairRounds = literal is null ? 2 : 0,
            Trace = new ChapterDraftTraceResponse { BuildVersion = "synthetic-ending-boundary" }
        };
        var sentinel = new ReachedCommit();
        var pipeline = new DraftPipeline(
            [new SemanticJudgeStep(new SemanticJudge(reviewer, NullLogger<SemanticJudge>.Instance), NullLogger<SemanticJudgeStep>.Instance), sentinel],
            NullLogger<DraftPipeline>.Instance);
        await pipeline.RunAsync(context, CancellationToken.None);
        return (context, reviewer, sentinel.Reached);
    }

    private sealed class ReachedCommit : IDraftPipelineStep
    {
        public bool Reached { get; private set; }
        public int Order => 100;
        public string Name => "CommitSentinel";
        public bool ShouldExecute(DraftPipelineContext c) => c.DraftValidated;
        public Task<bool> ExecuteAsync(DraftPipelineContext c,CancellationToken ct)
        {
            Reached = true;
            return Task.FromResult(true);
        }
    }

    private sealed class FakeReviewer(params string[] judgments) : ILlmClient
    {
        public string UserPrompt { get; private set; } = "";
        public int Calls { get; private set; }
        public Task<LlmChatResult> ChatAsync(string systemPrompt,string userPrompt,CancellationToken ct = default)
        {
            Calls++;
            UserPrompt=userPrompt;
            return Task.FromResult(new LlmChatResult { Content = judgments[Math.Min(Calls - 1, judgments.Length - 1)] });
        }
        public IAsyncEnumerable<string> ChatWithHistoryStreamAsync(string systemPrompt,IReadOnlyList<LlmHistoryMessage> history,string userMessage,CancellationToken ct=default)
            => throw new NotSupportedException();
    }
}
