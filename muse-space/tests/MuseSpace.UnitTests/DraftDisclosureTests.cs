using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Drafting.Steps;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Infrastructure.Persistence.Repositories;
using MuseSpace.Infrastructure.Prompt;

namespace MuseSpace.UnitTests;

public sealed partial class ChapterDraftValidationTests
{
    private sealed record Pair(string Id, int Chapter, string Allowed, string Restricted,
        string Positive, string Negative, bool Holdout, int? PositiveChapter, int? ReleaseChapter, string? Text);

    private static readonly Pair[] Pairs = JsonSerializer.Deserialize<Pair[]>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "DisclosurePairs.v1.json")),
        JsonSerializerOptions.Web)!;

    [Fact]
    public void BenchmarkHasIndependentControls()
    {
        Assert.Equal(12, Pairs.Select(x => x.Id).Distinct().Count());
        Assert.Equal(4, Pairs.Count(x => x.Holdout));
        foreach (var item in Pairs)
            Assert.True(item.Positive != item.Negative || item.Chapter != item.PositiveChapter);
    }

    [Theory]
    [InlineData("V1")]
    [InlineData("V2")]
    [InlineData("V5")]
    [InlineData("V3")]
    [InlineData("V4")]
    [InlineData("V6")]
    public async Task RestrictedMaterialIsForReviewOnly(string id)
    {
        var pair = Pairs.Single(x => x.Id == id);
        var result = await RunBoundary(pair, false);
        Assert.Contains(pair.Restricted, result.Review);
        Assert.DoesNotContain(pair.Restricted, result.Writer);
        Assert.DoesNotContain(pair.Restricted, result.Repair);
        Assert.DoesNotContain("评审暗号", result.Repair);
        Assert.Contains(pair.Allowed, result.Writer);
        Assert.Contains(pair.Allowed, result.Repair);
        Assert.Contains("不能自行拆信", result.Review);
        Assert.Contains("旧钟楼外的雨还没停", result.Writer);
        if (pair.PositiveChapter.HasValue)
        {
            var released = await RunBoundary(pair, true);
            Assert.Contains(pair.Restricted, released.Writer);
            Assert.Contains(pair.Restricted, released.Repair);
        }
    }

    [Theory]
    [InlineData("阿岑抬头。", "疑似越界")]
    [InlineData("阿岑回头。", "未核验")]
    [InlineData("抬头。", "未核验")]
    public async Task DisclosureShadowLocatesSpeakerWithoutDecidingRelease(string quote, string expected)
    {
        var contract = new ChapterContract { ChapterNumber = 3,
            Disclosures = [new("阿岑", "认得来人", "不能招呼", "不知姓名")] };
        var response = Accepted.TrimEnd()[..^1] + ",\"disclosure_checks\":" + JsonSerializer.Serialize(
            new[] { new { index = 1, actor = "阿岑", finding = "exceeded", quote } }) + "}";
        var verdict = await new SemanticJudge(new ScriptedClient(response), NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(contract, "阿岑抬头。", CancellationToken.None);
        Assert.True(verdict.Passed);
        Assert.Contains(expected, Assert.Single(verdict.ProgramChecks));
    }

    [Theory]
    [InlineData("V1", ChapterRevealLevel.ForeshadowOnly)]
    [InlineData("V2", ChapterRevealLevel.DirectAnomaly)]
    [InlineData("V3", ChapterRevealLevel.Confrontation)]
    [InlineData("V4", ChapterRevealLevel.DailyOnly)]
    [InlineData("V5", ChapterRevealLevel.ResolutionOrReveal)]
    [InlineData("V6", ChapterRevealLevel.ForeshadowOnly)]
    public async Task OrdinaryOriginalDoesNotTreatBackgroundAsPermission(string id, ChapterRevealLevel level)
    {
        var pair = Pairs.Single(x => x.Id == id);
        var result = await RunBoundary(pair, false, level);
        Assert.Contains(pair.Restricted, result.Review);
        Assert.Contains("不能自行拆信", result.Review);
        Assert.Contains("阿岑", result.Review);
        Assert.Contains("小乔并非铁匠", result.Review);
        Assert.DoesNotContain("评审暗号", result.Repair);
        foreach (var request in new[] { result.Writer, result.Repair })
        {
            Assert.DoesNotContain(pair.Restricted, request);
            Assert.Contains("旧钟楼外的雨还没停", request);
            Assert.Contains("阿岑不能自行拆信", request);
            Assert.Contains("门房里只剩一把椅子", request);
            Assert.Contains("小乔并非铁匠", request);
            Assert.DoesNotContain("巡夜人", request);
            Assert.DoesNotContain("小乔 = 铁匠", request);
        }
    }

    private static async Task<(string Writer, string Review, string Repair)> RunBoundary(Pair pair, bool release, ChapterRevealLevel? ordinary = null)
    {
        await using var db = NewDb();
        var project = new StoryProject { Name = "旧城", Description = pair.Restricted };
        var outline = new StoryOutline { StoryProjectId = project.Id, Name = "寻人", OutlineSummary = pair.Restricted };
        var actor = new Character
        {
            StoryProjectId = project.Id, StoryOutlineId = outline.Id, Name = "阿岑",
            PersonalitySummary = pair.Restricted, ForbiddenBehaviors = "不能自行拆信"
        };
        var previous = new Chapter
        {
            StoryProjectId = project.Id, StoryOutlineId = outline.Id, Number = 2,
            DraftText = "旧钟楼外的雨还没停。", DraftSummary = pair.Restricted
        };
        var chapter = new Chapter
        {
            StoryProjectId = project.Id, StoryOutlineId = outline.Id,
            Number = release ? pair.PositiveChapter!.Value : pair.Chapter,
            Goal = "阿岑到钟楼门前避雨", KeyCharacterIds = [actor.Id],
            Conflict = ordinary.HasValue ? "阿岑不能自行拆信" : null,
            AllowedRevealLevel = ordinary ?? ChapterRevealLevel.ForeshadowOnly
        };
        var first = new Chapter { StoryProjectId = project.Id, StoryOutlineId = outline.Id, Number = 1,
            DraftText = "门房里只剩一把椅子。小乔并非铁匠。巡夜人早已离开。裁缝留在铺子里。", DraftSummary = "门房里只剩一把椅子。" };
        db.AddRange(project, outline, actor, previous, chapter, first,
            new CanonFact { StoryProjectId = project.Id, StoryOutlineId = outline.Id, IsLocked = true,
                SourceChapterId = first.Id, FactType = "Identity", FactKey = "小乔", FactValue = "铁匠" },
            new CanonFact { StoryProjectId = project.Id, StoryOutlineId = outline.Id, IsLocked = true,
                SourceChapterId = first.Id, FactType = "Identity", FactKey = "巡夜人", FactValue = "裁缝" },
            new CanonFact { StoryProjectId = project.Id, StoryOutlineId = outline.Id, IsLocked = true,
                FactType = "Identity", FactKey = "未公开身份", FactValue = pair.Restricted },
            new WorldRule { StoryProjectId = project.Id, Title = "钟楼", Description = pair.Restricted, IsHardConstraint = true },
            new PlotThread { StoryProjectId = project.Id, Title = pair.Restricted, Visibility = PlotThreadVisibility.Project });
        await db.SaveChangesAsync();
        var options = JsonSerializer.Deserialize<GenerateChapterDraftRequest>(JsonSerializer.Serialize(new
        {
            disclosures = new[] { new { actor = actor.Name, knowledge = "仅评审掌握的资料：" + pair.Restricted,
                expression = release ? pair.Restricted : pair.Allowed, readerLimit = "不推断其他原因" } }
        }), JsonSerializerOptions.Web);
        var context = new DraftPipelineContext
        {
            Contract = ContractBuilder.Build(project.Id, chapter, outline, [previous, chapter], ordinary.HasValue ? null : options),
            Trace = new ChapterDraftTraceResponse { BuildVersion = "test" },
            Budget = TokenBudget.CreateDefault()
        };
        var chapters = new EfChapterRepository(db);
        var outlines = new EfStoryOutlineRepository(db);
        var ct = CancellationToken.None;
        await new ContinuityContextStep(chapters, outlines, new EfStoryProjectRepository(db),
            new SharpTokenCounter(), NullLogger<ContinuityContextStep>.Instance).ExecuteAsync(context, ct);
        await new CharacterContextStep(new EfCharacterRepository(db), NullLogger<CharacterContextStep>.Instance)
            .ExecuteAsync(context, ct);
        await new WorldRuleContextStep(new EfWorldRuleRepository(db), NullLogger<WorldRuleContextStep>.Instance)
            .ExecuteAsync(context, ct);
        await new FactContextStep(new EfCanonFactRepository(db), new EfChapterEventRepository(db), chapters,
            new EfPlotThreadRepository(db), outlines, NullLogger<FactContextStep>.Instance).ExecuteAsync(context, ct);
        Assert.True(await new PromptCompileStep(new FileSystemPromptTemplateProvider(Path.Combine(AppContext.BaseDirectory, "prompts")),
            new PromptTemplateRenderer(), new EfStyleProfileRepository(db), new SharpTokenCounter(),
            NullLogger<PromptCompileStep>.Instance).ExecuteAsync(context, ct));
        var llm = new ScriptedClient("阿岑站在门边，停下来。", Rejected.Replace("提前掌握能力", "评审暗号" + pair.Restricted),
            """{"edits":[]}""");
        var judge = new SemanticJudge(llm, NullLogger<SemanticJudge>.Instance);
        await new LlmGenerateStep(llm, NullLogger<LlmGenerateStep>.Instance).ExecuteAsync(context, ct);
        await new SemanticJudgeStep(judge, NullLogger<SemanticJudgeStep>.Instance).ExecuteAsync(context, ct);
        Assert.Equal(DraftState.Repairing, context.State);
        await new TargetedRepairStep(llm, judge, NullLogger<TargetedRepairStep>.Instance).ExecuteAsync(context, ct);
        Assert.Equal(3, llm.Prompts.Count);
        return (context.RenderedSystemPrompt + llm.Prompts[0], llm.Prompts[1], llm.Prompts[2]);
    }
}
