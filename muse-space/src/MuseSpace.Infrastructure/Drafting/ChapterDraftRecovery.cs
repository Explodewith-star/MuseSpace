using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>One explicit successor to a verified empty chapter's original source-evidence rejection.</summary>
public static class ChapterDraftRecovery
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string FailedEvidence = "SELECTED_SOURCE_EVIDENCE_HOLD";

    private sealed record Parent(Chapter Chapter, BackgroundTaskRecord Task, string TraceHash, SelectedPredecessorPin[] Pins);

    private static string PlanHash(Chapter c) =>
        ChapterStoryText.Fingerprint(JsonSerializer.Serialize(new { c.Title, c.Goal, c.Summary }, Json));

    private static ChapterDraftRecoverySource[] SourceShape(SelectedPredecessorPin[] pins) =>
        pins.Select(x => new ChapterDraftRecoverySource(x.ChapterId, x.TaskId, x.Version, x.FinalSha256, x.SummarySha256)).ToArray();

    private static Task<Chapter?> ReadChapter(MuseSpaceDbContext db, Guid owner, LocalDotPhases.Scope scope, CancellationToken ct) =>
        (from c in db.Chapters.AsNoTracking()
         join p in db.StoryProjects.AsNoTracking() on c.StoryProjectId equals p.Id
         join o in db.StoryOutlines.AsNoTracking() on c.StoryOutlineId equals o.Id
         where c.Id == scope.Chapter && p.Id == scope.Project && p.UserId == owner &&
             o.Id == scope.Outline && o.StoryProjectId == p.Id && o.Mode == GenerationMode.Original &&
             o.PreviousOutlineId == null && o.SourceNovelId == null
         select c).SingleOrDefaultAsync(ct);

    private static Task<string?> ReadTrace(MuseSpaceDbContext db, Guid task, CancellationToken ct) =>
        db.ChapterDraftTraces.AsNoTracking().Where(x => x.TaskId == task).Select(x => x.Payload).SingleOrDefaultAsync(ct);

    private static async Task<Parent?> ValidateParent(MuseSpaceDbContext db, LocalDotPhases.Scope scope,
        LocalDotPhases.RecoveryApproval approval, Guid owner, CancellationToken ct)
    {
        if (owner != scope.Owner || scope.Number != 2 || approval.ParentTask != scope.Chapter
            || scope.Expires <= DateTimeOffset.UtcNow) return null;
        var chapter = await ReadChapter(db, owner, scope, ct);
        if (chapter is null || !LocalDotPhases.Matches(scope, chapter, owner) ||
            chapter.Status != ChapterStatus.Planned || chapter.DraftText != null || chapter.FinalText != null ||
            chapter.DraftSummary != null || chapter.LastDraftTaskId != null || string.IsNullOrWhiteSpace(chapter.Goal))
            return null;

        var task = await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == approval.ParentTask &&
            t.UserId == owner && t.StoryProjectId == scope.Project && t.ChapterId == chapter.Id &&
            t.ChapterVersion == scope.Version && t.TaskType == BackgroundTaskType.ChapterDraftGeneration &&
            t.Provider == LocalDotPhases.Provider && t.Status == BackgroundTaskStatus.Failed &&
            t.FinishedAt != null && !t.PostProcessingPending && t.PostProcessingWarning == null &&
            t.TraceWarning == null && t.FailureCode == FailedEvidence, ct);
        if (task?.RequestId is not Guid oldRequest || oldRequest == Guid.Empty || string.IsNullOrWhiteSpace(task.HangfireJobId))
            return null;
        // The ordinary Hangfire parent must be durably completed as a job even though its business
        // outcome is a confirmed failed gate. Missing/processing/requeued/unknown is never eligible.
        var jobId = task.HangfireJobId;
        if (!long.TryParse(jobId, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var parentJob) || parentJob <= 0)
            return null;
        var jobState = await db.Database.SqlQuery<string>($"SELECT statename AS \"Value\" FROM hangfire.job WHERE id={parentJob}")
            .SingleOrDefaultAsync(ct);
        if (jobState != "Succeeded") return null;
        var raw = await ReadTrace(db, task.Id, ct);
        if (raw is null) return null;
        var trace = JsonSerializer.Deserialize<ChapterDraftTraceResponse>(raw, Json);
        if (trace is null || trace.RecoveryAttempt is not null || trace.ChapterVersion != scope.Version
            || trace.SavedTextHash is not null || trace.DerivedPublication is not null || trace.StagedDerived.Count != 0
            || trace.PostProcessing.Count != 0 || !trace.Steps.Any(x => x.Step == LocalDotPhases.SelectedEvidencePhase && x.Status == "Failed"))
            return null;
        var pins = DotLocalProofLedger.VerifyFailedRecoveryParent(scope, task.Id, task.RequestId, trace);
        if (pins is null || !await StagedDerivedPublication.VerifyPreviouslySelectedAsync(db, owner,
                scope.Project, scope.Outline, scope.Number, pins, ct))
            return null;
        return new(chapter, task, ChapterStoryText.Fingerprint(raw), pins);
    }

    private static Task<bool> AnySuccessor(MuseSpaceDbContext db, LocalDotPhases.Scope scope, Guid parent, CancellationToken ct) =>
        db.BackgroundTasks.AsNoTracking().AnyAsync(t => t.StoryProjectId == scope.Project && t.ChapterId == scope.Chapter &&
            t.Id != parent, ct);

    public static async Task<bool> CanBeginAsync(MuseSpaceDbContext db, LocalDotPhases.Scope scope,
        LocalDotPhases.RecoveryApproval approval, Guid owner, CancellationToken ct) =>
        !await AnySuccessor(db, scope, approval.ParentTask, ct) &&
        await ValidateParent(db, scope, approval, owner, ct) is not null;

    internal static async Task<ChapterDraftRecoveryTrace?> ReadAttemptAsync(MuseSpaceDbContext db, Guid task, CancellationToken ct)
    {
        var raw = await ReadTrace(db, task, ct);
        return raw is null ? null : JsonSerializer.Deserialize<ChapterDraftTraceResponse>(raw, Json)?.RecoveryAttempt;
    }

    public static async Task<(BackgroundTaskRecord Task, ChapterDraftRecoveryTrace Intent)?> FindAsync(
        MuseSpaceDbContext db, LocalDotPhases.Scope scope, LocalDotPhases.RecoveryApproval approval,
        Guid owner, Guid request, CancellationToken ct)
    {
        if (owner != scope.Owner || request == Guid.Empty || await ReadChapter(db, owner, scope, ct) is null) return null;
        var t = await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(x => x.ChapterId == scope.Chapter &&
            x.StoryProjectId == scope.Project && x.UserId == owner && x.RequestId == request &&
            x.Id != approval.ParentTask && x.ChapterVersion == scope.Version &&
            x.Provider == LocalDotPhases.Provider && x.TaskType == BackgroundTaskType.ChapterDraftGeneration, ct);
        if (t is null) return null;
        var i = await ReadAttemptAsync(db, t.Id, ct);
        return i is not null && i.TaskId == t.Id && i.ParentTaskId == approval.ParentTask &&
            i.RequestId == request && i.BasisVersion == scope.Version && i.AttemptId != Guid.Empty &&
            i.InstructionSha256 == ChapterStoryText.Fingerprint(approval.Instruction) ? (t, i) : null;
    }

    public static async Task<(BackgroundTaskRecord Task, ChapterDraftRecoveryTrace Intent)?> ReadPersistedAttemptAsync(
        MuseSpaceDbContext db, Guid owner, Guid project, Guid chapter, Guid request, CancellationToken ct)
    {
        if (request == Guid.Empty || owner == Guid.Empty) return null;
        var t = await (from c in db.Chapters.AsNoTracking()
            join p in db.StoryProjects.AsNoTracking() on c.StoryProjectId equals p.Id
            join o in db.StoryOutlines.AsNoTracking() on c.StoryOutlineId equals o.Id
            join x in db.BackgroundTasks.AsNoTracking() on c.Id equals x.ChapterId
            where p.Id == project && p.UserId == owner && c.Id == chapter && c.Number == 2 &&
                o.StoryProjectId == project && o.Mode == GenerationMode.Original && o.PreviousOutlineId == null &&
                o.SourceNovelId == null && x.StoryProjectId == project && x.UserId == owner && x.Id != chapter &&
                x.RequestId == request && x.Provider == LocalDotPhases.Provider && x.TaskType == BackgroundTaskType.ChapterDraftGeneration
            select x).SingleOrDefaultAsync(ct);
        if (t is null) return null;
        var i = await ReadAttemptAsync(db, t.Id, ct);
        if (i is null || i.AttemptId == Guid.Empty || i.ParentTaskId != chapter ||
            i.TaskId != t.Id || i.RequestId != request || i.BasisVersion != t.ChapterVersion) return null;
        return await db.BackgroundTasks.AsNoTracking().AnyAsync(p => p.Id == i.ParentTaskId &&
            p.ChapterId == chapter && p.StoryProjectId == project && p.UserId == owner && p.Provider == LocalDotPhases.Provider &&
            p.TaskType == BackgroundTaskType.ChapterDraftGeneration && p.Status == BackgroundTaskStatus.Failed &&
            p.FailureCode == FailedEvidence && p.RequestId != request, ct) ? (t, i) : null;
    }

    public static bool RequestMatches(LocalDotPhases.Scope scope, LocalDotPhases.RecoveryApproval approval,
        Guid owner, ChapterDraftRecoveryRequest request) =>
        owner == scope.Owner && request.RequestId != Guid.Empty && scope.Number == 2 && scope.Version != 0 &&
        scope.Version == request.ExpectedChapterVersion && approval.ParentTask == scope.Chapter &&
        request.ExpectedFailedTaskId == approval.ParentTask && request.Instruction is { Length: > 0 and <= 900 } &&
        string.Equals(request.Instruction.Trim(), approval.Instruction, StringComparison.Ordinal);

    public static async Task<(BackgroundTaskRecord Task, ChapterDraftRecoveryTrace Intent, bool Created)?> ReserveAsync(
        MuseSpaceDbContext db, LocalDotPhases.Scope scope, LocalDotPhases.RecoveryApproval approval, Guid owner,
        ChapterDraftRecoveryRequest request, CancellationToken ct)
    {
        if (!RequestMatches(scope, approval, owner, request)) return null;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        // Serialize every admitted successor through its original task row. A lock does not change the old row.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT \"Id\" FROM background_tasks WHERE \"Id\"={approval.ParentTask} FOR UPDATE", ct);
        if (await FindAsync(db, scope, approval, owner, request.RequestId, ct) is { } sent)
            return (sent.Task, sent.Intent, false);
        if (await AnySuccessor(db, scope, approval.ParentTask, ct)) return null;
        // Same existing write role and exact scope as private Commit: hold the actual
        // target + selected predecessor rows through reservation. No row is modified here.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT "Id" FROM public.chapters WHERE "StoryProjectId" = {scope.Project}
              AND "StoryOutlineId" = {scope.Outline} AND "Number" <= {scope.Number}
            ORDER BY "Number", "Id" FOR SHARE
            """, ct);
        var parent = await ValidateParent(db, scope, approval, owner, ct);
        if (parent is null || parent.Task.RequestId == request.RequestId) return null;
        var newTask = new BackgroundTaskRecord
        {
            Id = Guid.NewGuid(), UserId = owner, StoryProjectId = scope.Project, ChapterId = scope.Chapter,
            ChapterVersion = scope.Version, RequestId = request.RequestId, Provider = LocalDotPhases.Provider,
            TaskType = BackgroundTaskType.ChapterDraftGeneration, Status = BackgroundTaskStatus.Pending,
            Title = $"第 {scope.Number} 章 草稿生成（新尝试）", Stage = "排队待核"
        };
        var intent = new ChapterDraftRecoveryTrace(Guid.NewGuid(), parent.Task.Id, newTask.Id, request.RequestId,
            scope.Version, PlanHash(parent.Chapter), ChapterStoryText.Fingerprint(approval.Instruction),
            parent.TraceHash, SourceShape(parent.Pins));
        // Existing per-task trace and task row are the same durable transaction; neither touches live text.
        db.BackgroundTasks.Add(newTask);
        await db.SaveChangesAsync(ct);
        db.ChapterDraftTraces.Add(new ChapterDraftTrace
        {
            TaskId = newTask.Id, Payload = JsonSerializer.Serialize(new ChapterDraftTraceResponse {
                BuildVersion = ChapterDraftJob.BuildVersion, ChapterVersion = newTask.ChapterVersion, RecoveryAttempt = intent
            }, Json)
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.Entry(newTask).State = EntityState.Detached;
        return (newTask, intent, true);
    }

    internal static async Task<bool> VerifyRunningAsync(MuseSpaceDbContext db, LocalDotPhases.Scope scope,
        LocalDotPhases.RecoveryApproval approval, BackgroundTaskRecord task, ChapterDraftRecoveryTrace intent, CancellationToken ct)
    {
        if (intent.TaskId != task.Id || intent.ParentTaskId != approval.ParentTask || intent.TaskId == intent.ParentTaskId
            || intent.RequestId != task.RequestId || intent.BasisVersion != scope.Version
            || intent.InstructionSha256 != ChapterStoryText.Fingerprint(approval.Instruction)) return false;
        var old = await ValidateParent(db, scope, approval, scope.Owner, ct);
        return old is not null && old.TraceHash == intent.ParentTraceSha256 && PlanHash(old.Chapter) == intent.ChapterPlanSha256
            && SourceShape(old.Pins).SequenceEqual(intent.SelectedPredecessors);
    }
    // Called inside the existing private draft serializable transaction, after locking
    // predecessor rows and before performing the target xmin compare-and-write.
    internal static async Task<bool> VerifyCommitAsync(MuseSpaceDbContext db, LocalDotPhases.Scope scope,
        LocalDotPhases.RecoveryApproval approval, Guid taskId, ChapterDraftRecoveryTrace expected,
        SelectedPredecessorPin[] pins, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT "Id" FROM public.background_tasks
            WHERE "Id" = {approval.ParentTask} OR "Id" = {taskId} ORDER BY "Id" FOR SHARE
            """, ct);
        var task = await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId &&
            t.ChapterId == scope.Chapter && t.StoryProjectId == scope.Project && t.UserId == scope.Owner &&
            t.Provider == LocalDotPhases.Provider && t.TaskType == BackgroundTaskType.ChapterDraftGeneration &&
            t.Status == BackgroundTaskStatus.Running, ct);
        if (task is null) return false;
        var actual = await ReadAttemptAsync(db, taskId, ct);
        return actual is not null && JsonSerializer.Serialize(actual, Json) == JsonSerializer.Serialize(expected, Json)
            && SourceShape(pins).SequenceEqual(actual.SelectedPredecessors)
            && await VerifyRunningAsync(db, scope, approval, task, actual, ct);
    }

}
