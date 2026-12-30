using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuseSpace.Application.Services.Story;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Drafting.Steps;
using MuseSpace.Infrastructure.Persistence;
using MuseSpace.Infrastructure.Persistence.Entities;
using MuseSpace.Infrastructure.Persistence.Repositories;

namespace MuseSpace.UnitTests;

/// <summary>严重摩擦 1/3/4：放弃失败任务解锁、定稿重生成归档、写手可见资料注入。</summary>
public sealed class AuthorRecoveryTests
{
    private static MuseSpaceDbContext NewDb() => new TestDb(
        new DbContextOptionsBuilder<MuseSpaceDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed class TestDb(DbContextOptions<MuseSpaceDbContext> options) : MuseSpaceDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<NovelChunkEmbedding>().Ignore(e => e.Embedding);
        }
    }

    [Fact]
    public async Task AbandoningFailedTaskUnlocksChapterAndFinalizedChapterCanRegenerate()
    {
        await using var db = NewDb();
        var projectId = Guid.NewGuid();
        var chapter = new Chapter
        {
            StoryProjectId = projectId, StoryOutlineId = Guid.NewGuid(), Number = 1, Goal = "入村",
            FinalText = "旧定稿", DraftText = "新草稿", Status = ChapterStatus.Finalized,
        };
        var failed = new BackgroundTaskRecord
        {
            StoryProjectId = projectId, ChapterId = chapter.Id,
            TaskType = BackgroundTaskType.ChapterDraftGeneration, Status = BackgroundTaskStatus.Failed,
            FailureCode = ChapterDraftTracker.UnconfirmedReceipt,
            StartedAt = DateTime.UtcNow.AddMinutes(-20), FinishedAt = DateTime.UtcNow.AddMinutes(-5),
        };
        var protectedTask = new BackgroundTaskRecord
        {
            StoryProjectId = projectId, ChapterId = Guid.NewGuid(),
            TaskType = BackgroundTaskType.ApprovedBlankChapterDraft, Status = BackgroundTaskStatus.Failed,
            FailureCode = "PROTECTED_MODEL_RECEIPT_UNCONFIRMED",
        };
        db.Chapters.Add(chapter);
        db.BackgroundTasks.AddRange(failed, protectedTask);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var tracker = new ChapterDraftTracker(db);
        Assert.False((await tracker.DescribeReceiptAsync(failed, default)).CanSubmitNewRequest);
        Assert.False(await tracker.AbandonFailedTaskAsync(
            projectId, protectedTask.ChapterId!.Value, protectedTask.Id, default));
        Assert.True(await tracker.AbandonFailedTaskAsync(projectId, chapter.Id, failed.Id, default));
        var refreshed = await tracker.FindAsync(projectId, chapter.Id, failed.Id, default);
        Assert.True(refreshed is { AbandonedByAuthor: true });
        Assert.True((await tracker.DescribeReceiptAsync(refreshed!, default)).CanSubmitNewRequest);

        var repo = new EfChapterRepository(db);
        var service = new ChapterAppService(repo, null!, null!);
        var (resp, reason) = await service.AdoptDraftAsync(projectId, chapter.Id, overrideExisting: true);
        Assert.True(resp is { Adopted: true } && reason is null);
        var versions = await service.ListFinalVersionsAsync(projectId, chapter.Id);
        Assert.Single(versions);
        Assert.Equal("旧定稿", versions[0].FinalText);
        Assert.Equal("新草稿", (await repo.GetByIdAsync(projectId, chapter.Id))?.FinalText);
    }

    [Fact]
    public async Task OnlyWriterVisibleWorldRulesReachWriterSide()
    {
        await using var db = NewDb();
        var projectId = Guid.NewGuid(); var outlineId = Guid.NewGuid();
        db.WorldRules.AddRange(
            new WorldRule { StoryProjectId = projectId, Title = "村民不知已死", Description = "以活人自居", IsHardConstraint = true, WriterVisible = true },
            new WorldRule { StoryProjectId = projectId, Title = "真相", Description = "抚恤冒领", IsHardConstraint = true, WriterVisible = false });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var step = new WorldRuleContextStep(new EfWorldRuleRepository(db), NullLogger<WorldRuleContextStep>.Instance);
        var ctx = new MuseSpace.Application.Drafting.Pipeline.DraftPipelineContext
        {
            ProjectId = projectId, OutlineId = outlineId,
            Contract = new MuseSpace.Application.Drafting.Pipeline.ChapterContract
                { ProjectId = projectId, OutlineId = outlineId, ChapterNumber = 1 },
        };
        await step.ExecuteAsync(ctx, default);
        var writer = ctx.OriginalEvidence.GetValueOrDefault("world_rules", "");
        Assert.Contains("村民不知已死", writer);
        Assert.DoesNotContain("抚恤冒领", writer);
        Assert.Contains("抚恤冒领", ctx.PromptVariables["world_rules"]);
    }
}
