using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Drafting.Steps;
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
    public async Task ReceiptAdmissionBindsOwnerRequestAndBodyAcrossConcurrentContexts()
    {
        await using var db = ReceiptDb();
        var chapter = await AddReceiptChapter(db);
        var key = Guid.NewGuid();
        var request = new GenerateChapterDraftRequest { RequestId = key, ReferenceText = "合成参考" };
        var fingerprint = ChapterDraftTracker.SubmissionFingerprint(request);
        async Task<(BackgroundTaskRecord Task, bool Created)> Submit()
        {
            await using var fresh = ReceiptDb();
            return await new ChapterDraftTracker(fresh)
                .CreateAsync(chapter, null, key, default, submissionSha256: fingerprint);
        }

        var outcomes = await Task.WhenAll(Submit(), Submit(), Submit());
        var original = Assert.Single(outcomes, item => item.Created).Task;
        Assert.All(outcomes, item => Assert.Equal(original.Id, item.Task.Id));
        var tracker = new ChapterDraftTracker(db);
        Assert.Equal(original.Id, (await tracker.FindRequestAsync(chapter.StoryProjectId, chapter.Id, key, null, default))!.Id);
        Assert.Null(await tracker.FindRequestAsync(chapter.StoryProjectId, chapter.Id, key, Guid.NewGuid(), default));
        Assert.Null(await tracker.FindRequestAsync(chapter.StoryProjectId, chapter.Id, Guid.NewGuid(), null, default));
        Assert.True(await tracker.MatchesSubmissionAsync(original.Id, fingerprint, default));
        Assert.False(await tracker.MatchesSubmissionAsync(original.Id,
            ChapterDraftTracker.SubmissionFingerprint(new() { RequestId = key, ReferenceText = "其他参考" }), default));

        Assert.True(await tracker.StartAsync(original.Id, default));
        await tracker.FinishAsync(original, BackgroundTaskStatus.Running, ChapterDraftTracker.ExpiredReceipt,
            ChapterDraftTracker.UnconfirmedReceiptMessage, default);
        var competing = await tracker.CreateAsync(chapter, null, Guid.NewGuid(), default, submissionSha256: fingerprint);
        Assert.False(competing.Created);
        Assert.Equal(original.Id, competing.Task.Id);
        Assert.False(await tracker.StartAsync(original.Id, default));
    }

    [SandboxFact]
    public async Task RetryAdmissionUsesPersistedDispatchProofRatherThanFailureCode()
    {
        await using var db = ReceiptDb();
        var tracker = new ChapterDraftTracker(db);
        foreach (var started in new[] { false, true })
        {
            var chapter = await AddReceiptChapter(db);
            var key = Guid.NewGuid();
            var (task, _) = await tracker.CreateAsync(chapter, null, key, default);
            Assert.True(await tracker.StartAsync(task.Id, default));
            var trace = new ChapterDraftTraceResponse
            {
                BuildVersion = "fixture", ModelDispatchStarted = started,
                WriterRequested = started, WriterResponded = started
            };
            if (started)
            {
                trace.OriginalWriterReply = " ";
                trace.OriginalWriterReplySha256 = ChapterIdentityPolicy.SHA(" ");
                trace.WriterInputTokens = 48;
                trace.WriterOutputTokens = 22;
                var wrong = new ChapterWriterReceipt(task.Id, Guid.NewGuid(), "fixture", DateTimeOffset.UtcNow, true, true, 48, 22);
                trace.WriterReceipt = wrong;
                await Assert.ThrowsAnyAsync<Exception>(() => tracker.SaveTraceAsync(task.Id, trace, default));
                trace.WriterReceipt = wrong with { RequestId = key };
            }
            await tracker.FinishAsync(task, BackgroundTaskStatus.Running, "MODEL_EMPTY", "合成失败", default, trace: trace);

            var original = (await tracker.FindRequestAsync(chapter.StoryProjectId, chapter.Id, key, null, default))!;
            var state = await tracker.DescribeReceiptAsync(original, default);
            Assert.Equal(started ? "usageRecorded" : "notStarted", state.CostState);
            Assert.Equal(!started, state.CanSubmitNewRequest);
            var newKey = Guid.NewGuid();
            var next = await tracker.CreateAsync(chapter, null, newKey, default);
            Assert.Equal(!started, next.Created);
            if (started) Assert.Equal(task.Id, next.Task.Id);
        }
    }

    [SandboxFact]
    public async Task ReadbackNeverConfirmsNoDispatchFromDamagedOrConflictingTrace()
    {
        await using var db = ReceiptDb();
        var tracker = new ChapterDraftTracker(db);
        var cases = new (string Name, string? Payload, string Receipt, string Cost)[]
        {
            ("no trace", null, "missing", "notStarted"),
            ("dispatched", """{"buildVersion":"fixture","writerRequested":true,"writerInputTokens":48,"modelDispatchStarted":true}""", "unconfirmed", "unknown"),
            ("invalid token type", """{"buildVersion":"fixture","writerRequested":true,"writerInputTokens":"invalid","modelDispatchStarted":true}""", "unconfirmed", "unknown"),
            ("numeric string token count", """{"buildVersion":"fixture","writerInputTokens":"0","modelDispatchStarted":false}""", "unconfirmed", "unknown"),
            ("missing build version", """{"writerRequested":true,"writerInputTokens":48,"modelDispatchStarted":true}""", "unconfirmed", "unknown"),
            ("conflicting dispatch facts", """{"buildVersion":"fixture","writerInputTokens":48,"modelDispatchStarted":false}""", "unconfirmed", "unknown"),
            ("duplicate requested true then false", """{"buildVersion":"fixture","writerRequested":true,"writerRequested":false}""", "unconfirmed", "unknown"),
            ("duplicate requested false then true", """{"buildVersion":"fixture","writerRequested":false,"writerRequested":true}""", "unconfirmed", "unknown"),
            ("identical duplicated value", """{"buildVersion":"fixture","writerRequested":false,"writerRequested":false}""", "unconfirmed", "unknown"),
            ("case alias dispatch true then false", """{"buildVersion":"fixture","modelDispatchStarted":true,"ModelDispatchStarted":false}""", "unconfirmed", "unknown"),
            ("case alias dispatch false then true", """{"buildVersion":"fixture","MODELDispatchStarted":false,"modelDispatchStarted":true}""", "unconfirmed", "unknown"),
            ("single case alias", """{"buildVersion":"fixture","WriterRequested":false}""", "unconfirmed", "unknown"),
            ("nested duplicate", """{"buildVersion":"fixture","contract":{"nested":[{"value":1,"VALUE":1}]},"modelDispatchStarted":false}""", "unconfirmed", "unknown"),
        };
        var outcomes = new List<(string Name, string Receipt, string Cost)>();
        foreach (var item in cases)
        {
            var chapter = await AddReceiptChapter(db);
            var task = new BackgroundTaskRecord
            {
                Title = "合成排队终止", StoryProjectId = chapter.StoryProjectId, ChapterId = chapter.Id,
                RequestId = Guid.NewGuid(), ChapterVersion = chapter.Version, Provider = "DotCloud",
                TaskType = BackgroundTaskType.ChapterDraftGeneration, Status = BackgroundTaskStatus.Failed,
                FailureCode = "QUEUE_TIMEOUT", FinishedAt = DateTime.UtcNow,
            };
            db.BackgroundTasks.Add(task);
            if (item.Payload is { } payload)
                db.ChapterDraftTraces.Add(new ChapterDraftTrace { TaskId = task.Id, Payload = payload });
            await db.SaveChangesAsync();

            async Task<string> Snapshot() => JsonSerializer.Serialize(new
            {
                Chapter = await db.Chapters.AsNoTracking().SingleAsync(c => c.Id == chapter.Id),
                Tasks = await db.BackgroundTasks.AsNoTracking().Where(t => t.ChapterId == chapter.Id).ToListAsync(),
                Trace = await db.ChapterDraftTraces.AsNoTracking().SingleOrDefaultAsync(t => t.TaskId == task.Id),
            });
            var before = await Snapshot();
            var status = await tracker.DescribeReceiptAsync(task, default);
            Assert.Equal(before, await Snapshot());
            outcomes.Add((item.Name, status.ReceiptState ?? "", status.CostState ?? ""));
        }
        Assert.Equal(cases.Select(c => (c.Name, c.Receipt, c.Cost)), outcomes);
    }

    [SandboxFact]
    public async Task LateReplyCannotEnterTraceAndPersistedReplyCanBeReadAfterConnectionChanges()
    {
        await using var db = ReceiptDb();
        var chapter = await AddReceiptChapter(db);
        var tracker = new ChapterDraftTracker(db);
        var key = Guid.NewGuid();
        var (task, _) = await tracker.CreateAsync(chapter, null, key, default,
            submissionSha256: ChapterDraftTracker.SubmissionFingerprint(new() { RequestId = key }));
        Assert.True(await tracker.StartAsync(task.Id, default));
        var trace = new ChapterDraftTraceResponse
        {
            BuildVersion = "fixture",
            WriterRequested = true,
            WriterResponded = true,
            OriginalWriterReply = "合成回执",
            OriginalWriterReplySha256 = ChapterIdentityPolicy.SHA("合成回执"),
            WriterInputTokens = 12,
            WriterOutputTokens = 8,
        };
        await tracker.SaveTraceAsync(task.Id, trace, default);
        await db.BackgroundTasks.Where(t => t.Id == task.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.StartedAt, DateTime.UtcNow.AddMinutes(-17)));
        await tracker.FinishAsync(task, BackgroundTaskStatus.Running, ChapterDraftTracker.ExpiredReceipt,
            ChapterDraftTracker.UnconfirmedReceiptMessage, default);
        await using var reopened = ReceiptDb();
        var cold = new ChapterDraftTracker(reopened);
        var original = (await cold.FindRequestAsync(chapter.StoryProjectId, chapter.Id, key, null, default))!;
        var receipt = await cold.DescribeReceiptAsync(original, default);
        Assert.Equal("received", receipt.ReceiptState);
        Assert.Equal("usageRecorded", receipt.CostState);
        Assert.Equal("合成回执", (await cold.ReadTraceAsync(chapter.StoryProjectId, chapter.Id, task.Id, default))!.Trace!.OriginalWriterReply);

        var second = await AddReceiptChapter(reopened);
        var (late, _) = await cold.CreateAsync(second, null, null, default);
        Assert.True(await cold.StartAsync(late.Id, default));
        await reopened.BackgroundTasks.Where(t => t.Id == late.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.StartedAt, DateTime.UtcNow.AddMinutes(-17)));
        await Assert.ThrowsAnyAsync<Exception>(() => cold.SaveTraceAsync(late.Id, trace, default));
        Assert.Null((await cold.ReadTraceAsync(second.StoryProjectId, second.Id, late.Id, default))!.Trace);
    }

    [SandboxFact]
    public async Task TrackedDraftCannotReplaceAdoptionOrWriteAfterAuthorOrPredecessorChanges()
    {
        foreach (var change in new[] { "adopted", "owner", "predecessor", "expired" })
        {
            await using var db = ReceiptDb();
            var chapter = await AddReceiptChapter(db);
            chapter.Number = 2;
            var prior = new Chapter { StoryProjectId = chapter.StoryProjectId, StoryOutlineId = chapter.StoryOutlineId,
                Number = 1, FinalText = "合成前稿", Status = ChapterStatus.Finalized };
            db.Chapters.Add(prior);
            await db.SaveChangesAsync();
            var tracker = new ChapterDraftTracker(db);
            var (task, _) = await tracker.CreateAsync(chapter, null, null, default);
            Assert.True(await tracker.StartAsync(task.Id, default));
            if (change == "adopted")
                await db.Chapters.Where(c => c.Id == chapter.Id).ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.FinalText, "合成定稿").SetProperty(c => c.Status, ChapterStatus.Finalized));
            if (change == "owner")
            {
                var newOwner = new User { Id = Guid.NewGuid(), PhoneNumber = "000" + Random.Shared.NextInt64(10000000, 99999999) };
                db.Users.Add(newOwner);
                await db.SaveChangesAsync();
                await db.StoryProjects.Where(p => p.Id == chapter.StoryProjectId)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.UserId, (Guid?)newOwner.Id));
            }
            if (change == "predecessor")
                await db.Chapters.Where(c => c.Id == prior.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.FinalText, "合成前稿修改"));
            if (change == "expired")
                await db.BackgroundTasks.Where(t => t.Id == task.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.StartedAt, DateTime.UtcNow.AddMinutes(-17)));
            db.ChangeTracker.Clear();

            var context = new DraftPipelineContext
            {
                TaskId = task.Id, ExpectedChapterVersion = chapter.Version, DraftValidated = true, DraftText = "拟写入的合成草稿",
                Contract = new ChapterContract
                {
                    ProjectId = chapter.StoryProjectId, ChapterId = chapter.Id, OutlineId = chapter.StoryOutlineId,
                    ContinuationSource = new(prior.Id, prior.StoryOutlineId, prior.Number, null, true,
                        ChapterStoryText.Fingerprint("合成前稿"))
                },
            };
            var step = new CommitStep(new EfChapterRepository(db), NullLogger<CommitStep>.Instance);
            Assert.False(await step.ExecuteAsync(context, default));
            var remaining = await tracker.ReadChapterAsync(chapter.StoryProjectId, chapter.Id, default);
            Assert.Null(remaining!.DraftText);
            Assert.Null(remaining.LastDraftTaskId);
            if (change == "adopted") Assert.Equal("合成定稿", remaining.FinalText);
        }
    }

    private static MuseSpaceDbContext ReceiptDb()
    {
        var config = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MUSESPACE_TEST_DB"));
        Assert.Equal("127.0.0.1", config.Host);
        Assert.Equal("muse_sandbox", config.Database);
        return new MuseSpaceDbContext(new DbContextOptionsBuilder<MuseSpaceDbContext>()
            .UseNpgsql(config.ConnectionString, pg => pg.UseVector()).Options);
    }

    private static async Task<Chapter> AddReceiptChapter(MuseSpaceDbContext db)
    {
        var project = new StoryProject { Name = "隔离回执测试" };
        var outline = new StoryOutline { StoryProjectId = project.Id, Name = "合成大纲" };
        var chapter = new Chapter { StoryProjectId = project.Id, StoryOutlineId = outline.Id, Number = 1 };
        db.AddRange(project, outline, chapter);
        await db.SaveChangesAsync();
        return chapter;
    }

    [SandboxFact]
    public async Task BrowserHistoryFixtureUsesRealStoredBodiesAcrossPages()
    {
        var config = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MUSESPACE_TEST_DB"));
        Assert.Equal("127.0.0.1", config.Host);
        Assert.Equal("muse_sandbox", config.Database);
        var opts = new DbContextOptionsBuilder<MuseSpaceDbContext>()
            .UseNpgsql(config.ConnectionString, pg => pg.UseVector()).Options;
        await using var db = new MuseSpaceDbContext(opts);
        var project = new StoryProject { Name = "草稿历史验收" };
        var outline = new StoryOutline { StoryProjectId = project.Id, Name = "验收分卷", IsDefault = true };
        var chapter = new Chapter { StoryProjectId = project.Id, StoryOutlineId = outline.Id, Number = 1,
            Title = "历史验收", Goal = "过桥寻人", DraftText = "乙稿独有的石桥。" };
        db.AddRange(project, outline, chapter);
        var runs = new List<Guid>();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        for (int n = 0; n < 18; n++)
        {
            var task = new BackgroundTaskRecord
            {
                ChapterId = chapter.Id, StoryProjectId = project.Id, Title = "历史验收",
                TaskType = BackgroundTaskType.ChapterDraftGeneration, CreatedAt = DateTime.UtcNow.AddMinutes(-n),
                Status = n is 1 or 2 ? BackgroundTaskStatus.Completed : BackgroundTaskStatus.Failed,
                CandidateText = n == 0 ? "未采用的丙稿" : null
            };
            db.Add(task);
            runs.Add(task.Id);
            if (n == 1) chapter.LastDraftTaskId = task.Id;
            if (n == 0) db.Add(new ChapterDraftTrace { TaskId = task.Id, Payload = "{}" });
            if (n == 3)
            {
                var mixed = await ChapterDraftValidationTests.MixedActionTrace();
                task.CandidateText = mixed.OriginalDraft;
                task.FailureCode = "VALIDATION_UNAVAILABLE";
                db.Add(new ChapterDraftTrace { TaskId = task.Id, Payload = JsonSerializer.Serialize(mixed, json) });
            }
            if (n is not (1 or 2)) continue;
            var text = n == 1 ? chapter.DraftText : "甲稿独有的纸灯。";
            var hash = ChapterStoryText.Fingerprint(text);
            const string before = "城里的最后一盏灯在夜里熄灭了。";
            var trace = new ChapterDraftTraceResponse { BuildVersion = "fixture", OriginalDraft = n == 1 ? before : text, SavedTextHash = hash };
            if (n == 1)
            {
                trace.Reviews.Add(new(0, "Rejected", 0.934, [], [new(1, true, true, before, [before])],
                    null, null, "测试系统", "初轮 " + before, TextHash: ChapterStoryText.Fingerprint(before)));
                trace.Repairs.Add(new(1, "测试替换", text));
            }
            trace.Reviews.Add(new(n == 1 ? 1 : 0, "Passed", n == 1 ? 0.91 : 0.82, [], [new(1, true, true, text, [text])],
                null, null, "测试系统", "本轮评审 " + text, TextHash: hash, ReviewModel: "fixture", RuleVersion: "evidence-v2"));
            db.Add(new ChapterDraftTrace { TaskId = task.Id, Payload = JsonSerializer.Serialize(trace, json) });
        }
        await db.SaveChangesAsync();
        var tracker = new ChapterDraftTracker(db);
        Assert.Equal(15, (await tracker.ListRunsAsync(project.Id, chapter.Id, 0, default)).Runs.Count);
        Assert.Single((await tracker.ListRunsAsync(project.Id, chapter.Id, 15, default, BackgroundTaskStatus.Failed)).Runs);
        Assert.Null((await tracker.FindAsync(project.Id, chapter.Id, runs[1], default))!.CandidateText);
        var partial = await tracker.ReadTraceAsync(project.Id, chapter.Id, runs[0], default);
        Assert.Null(partial!.Trace);
        Assert.Contains("快照格式异常", partial.Task.TraceWarning);
        Assert.Equal("未采用的丙稿", partial.CandidateText);
        if (Environment.GetEnvironmentVariable("MUSESPACE_TEST_FIXTURE") is { } path)
        {
            var cleanChapter = await AddReceiptChapter(db);
            cleanChapter.Goal = "过桥寻人";
            await db.SaveChangesAsync();
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
            {
                project = project.Id, chapter = chapter.Id, runs,
                cleanProject = cleanChapter.StoryProjectId, cleanChapter = cleanChapter.Id,
            }));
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
        var contract = JsonSerializer.SerializeToElement(new { projectId = project.Id, chapterId = chapter.Id,
            outlineId = outline.Id, chapterNumber = chapter.Number });
        Assert.True(old.MatchesContract(contract));
        Assert.False((old with { Number = 2 }).MatchesContract(contract));
        Assert.False((old with { OutlineId = Guid.NewGuid() }).MatchesContract(contract));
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
