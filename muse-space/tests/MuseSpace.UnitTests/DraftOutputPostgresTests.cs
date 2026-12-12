using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Infrastructure.Persistence;
using MuseSpace.Infrastructure.Persistence.Repositories;
using Npgsql;

namespace MuseSpace.UnitTests;

// The Linux sandbox runs this after its normal HTTP smoke checks, before
// discarding its private database. Never fall back to an application connection.
public sealed class DraftOutputPostgresTests
{
    public sealed class SandboxFactAttribute : FactAttribute
    {
        public SandboxFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MUSESPACE_TEST_DB")))
                Skip = "Run scripts/cloud-sandbox.sh --smoke with MUSESPACE_TEST_DRAFT_OUTPUTS=1";
        }
    }

    [SandboxFact]
    public async Task LateAndRepeatedOutputIsIsolatedAndRollbackDoesNotConsumeReceipt()
    {
        var config = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MUSESPACE_TEST_DB"));
        Assert.Equal("127.0.0.1", config.Host);
        Assert.Equal("muse_sandbox", config.Database);
        var opts = new DbContextOptionsBuilder<MuseSpaceDbContext>()
            .UseNpgsql(config.ConnectionString, pg => pg.UseVector()).Options;
        await using var db = new MuseSpaceDbContext(opts);
        var project = new StoryProject { Name = "测试隔离" };
        var outline = new StoryOutline { StoryProjectId = project.Id, Name = "测试大纲" };
        var chapter = new Chapter { StoryProjectId = project.Id, StoryOutlineId = outline.Id, Number = 1 };
        db.AddRange(project, outline, chapter);
        DraftOrigin Seed(string text)
        {
            var task = new BackgroundTaskRecord { StoryProjectId = project.Id, ChapterId = chapter.Id,
                TaskType = BackgroundTaskType.ChapterDraftGeneration, Status = BackgroundTaskStatus.Completed };
            var hash = ChapterStoryText.Fingerprint(text);
            var trace = new ChapterDraftTraceResponse { BuildVersion = "fixture", OriginalDraft = text, SavedTextHash = hash };
            db.AddRange(task, new ChapterDraftTrace { TaskId = task.Id,
                Payload = JsonSerializer.Serialize(trace, new JsonSerializerOptions(JsonSerializerDefaults.Web)) });
            return new(project.Id, chapter.Id, task.Id, outline.Id, 1, hash);
        }
        var old = Seed("甲稿独有的灯");
        var current = Seed("乙稿独有的桥");
        var sameText = Seed("乙稿独有的桥");
        chapter.DraftText = "乙稿独有的桥";
        chapter.LastDraftTaskId = current.TaskId;
        ChapterEvent Event(string value, bool? manual) => new()
        {
            StoryProjectId = project.Id, StoryOutlineId = outline.Id, ChapterId = chapter.Id,
            EventType = "测试", EventText = value, AuthorManaged = manual,
            SourceDraftTaskId = manual == false ? current.TaskId : null,
            SourceTextHash = manual == false ? current.Hash : null
        };
        db.AddRange(Event("作者保留", true), Event("历史不明", null));
        await db.SaveChangesAsync();
        var repo = new EfChapterEventRepository(db);
        var tracker = new ChapterDraftTracker(db);
        await using (var failed = await DraftOutputWrite.BeginAsync(db, current, "events", []))
        {
            Assert.True(failed.CanApply);
            await repo.ReplaceAutomaticAsync(project.Id, chapter.Id, [Event("必须回滚", false)]);
            // Simulate failure between the write and commit.
        }
        Assert.DoesNotContain(await repo.GetByChapterAsync(project.Id, chapter.Id), ev => ev.EventText == "必须回滚");
        await using (var first = await DraftOutputWrite.BeginAsync(db, current, "events", [new("桥", "乙稿独有的桥")], true))
        {
            Assert.True(first.CanApply);
            await repo.ReplaceAutomaticAsync(project.Id, chapter.Id, [Event("乙稿独有的桥", false)]);
            await first.CommitAsync();
        }
        await using (var late = await DraftOutputWrite.BeginAsync(db, old, "events", [new("灯", "甲稿独有的灯")], true))
            Assert.False(late.CanApply);
        await using (var retry = await DraftOutputWrite.BeginAsync(db, current, "events", []))
        {
            Assert.False(retry.CanApply);
            Assert.True(retry.AlreadyApplied);
        }
        await using (var other = await DraftOutputWrite.BeginAsync(db, sameText, "style", [new("同文不同任务", "不得混入")]))
            Assert.False(other.CanApply);
        var active = await repo.GetByChapterAsync(project.Id, chapter.Id);
        Assert.Equal(2, active.Count);
        Assert.Contains(active, ev => ev.AuthorManaged == true);
        Assert.Contains(active, ev => ev.SourceDraftTaskId == current.TaskId && ev.EventText == "乙稿独有的桥");
        Assert.Single(await repo.GetUnattributedAsync(project.Id, chapter.Id));
        var a = await tracker.ReadTraceAsync(project.Id, chapter.Id, old.TaskId, default);
        var b = await tracker.ReadTraceAsync(project.Id, chapter.Id, current.TaskId, default);
        Assert.True(Assert.Single(a!.Trace!.PostProcessing).Archived);
        Assert.Equal("甲稿独有的灯", a.Trace.PostProcessing[0].Items.Single().Detail);
        Assert.False(Assert.Single(b!.Trace!.PostProcessing).Archived);
        await db.Chapters.Where(c => c.Id == chapter.Id).ExecuteUpdateAsync(set => set.SetProperty(c => c.FinalText, "人工定稿"));
        Assert.True(Assert.Single(await repo.GetByChapterAsync(project.Id, chapter.Id)).AuthorManaged);
        await using var afterFinal = await DraftOutputWrite.BeginAsync(db, current, "facts", [], true);
        Assert.False(afterFinal.CanApply);
    }
}
