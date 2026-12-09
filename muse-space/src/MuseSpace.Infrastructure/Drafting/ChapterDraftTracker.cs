using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Persistence;
using Npgsql;

namespace MuseSpace.Infrastructure.Drafting;

public sealed class ChapterDraftTracker(MuseSpaceDbContext db)
{
    public static readonly TimeSpan QueueTimeout = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan RecoveryGrace = TimeSpan.FromMinutes(1);

    public Task<Chapter?> ReadChapterAsync(Guid projectId, Guid chapterId, CancellationToken ct) =>
        db.Chapters.AsNoTracking().SingleOrDefaultAsync(c => c.StoryProjectId == projectId && c.Id == chapterId, ct);

    private IQueryable<BackgroundTaskRecord> ForChapter(Guid projectId, Guid chapterId) =>
        db.BackgroundTasks.AsNoTracking().Where(t => t.StoryProjectId == projectId && t.ChapterId == chapterId
            && t.TaskType == BackgroundTaskType.ChapterDraftGeneration);

    public Task<BackgroundTaskRecord?> FindAsync(Guid projectId, Guid chapterId, Guid? taskId, CancellationToken ct) =>
        ForChapter(projectId, chapterId).Where(t => taskId == null || t.Id == taskId)
            .OrderByDescending(t => t.CreatedAt).FirstOrDefaultAsync(ct);

    public Task<Guid?> FindReviewIdAsync(Guid projectId, Guid chapterId, CancellationToken ct) =>
        ForChapter(projectId, chapterId).Where(t => t.CandidateText != null)
            .OrderByDescending(t => t.CreatedAt).Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);

    private Task<BackgroundTaskRecord?> FindSubmissionAsync(Chapter chapter, Guid? requestId, CancellationToken ct) =>
        ForChapter(chapter.StoryProjectId, chapter.Id)
            .Where(t => (requestId != null && t.RequestId == requestId)
                || t.Status == BackgroundTaskStatus.Running || t.Status == BackgroundTaskStatus.Pending)
            .OrderByDescending(t => requestId != null && t.RequestId == requestId)
            .FirstOrDefaultAsync(ct);

    public async Task<(BackgroundTaskRecord Task, bool Created)> CreateAsync(
        Chapter chapter, Guid? userId, Guid? requestId, CancellationToken ct)
    {
        var existing = await FindSubmissionAsync(chapter, requestId, ct);
        if (existing is not null) return (existing, false);

        var record = new BackgroundTaskRecord
        {
            StoryProjectId = chapter.StoryProjectId,
            ChapterId = chapter.Id,
            ChapterVersion = chapter.Version,
            UserId = userId,
            RequestId = requestId,
            TaskType = BackgroundTaskType.ChapterDraftGeneration,
            Status = BackgroundTaskStatus.Pending,
            Title = $"第 {chapter.Number} 章 草稿生成",
            Stage = "排队中",
        };
        db.BackgroundTasks.Add(record);
        try
        {
            await db.SaveChangesAsync(ct);
            db.Entry(record).State = EntityState.Detached;
            return (record, true);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.Entry(record).State = EntityState.Detached;
            var concurrent = await FindSubmissionAsync(chapter, requestId, ct);
            if (concurrent is null) throw;
            return (concurrent, false);
        }
    }

    public Task SetJobIdAsync(Guid taskId, string jobId, CancellationToken ct) =>
        db.BackgroundTasks.Where(t => t.Id == taskId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.HangfireJobId, jobId), ct);

    public async Task<bool> StartAsync(Guid taskId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var updated = await db.BackgroundTasks.Where(t => t.Id == taskId && t.Status == BackgroundTaskStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, BackgroundTaskStatus.Running)
                .SetProperty(t => t.Progress, 5)
                .SetProperty(t => t.Stage, "准备生成")
                .SetProperty(t => t.StartedAt, now)
                .SetProperty(t => t.UpdatedAt, now), ct);
        return updated == 1;
    }

    public Task SetStageAsync(Guid taskId, string stage, int progress, CancellationToken ct) =>
        db.BackgroundTasks.Where(t => t.Id == taskId && t.Status == BackgroundTaskStatus.Running)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Stage, stage).SetProperty(t => t.Progress, progress)
                .SetProperty(t => t.UpdatedAt, DateTime.UtcNow), ct);

    public Task SetModelAsync(Guid taskId, string provider, string? model, CancellationToken ct) =>
        db.BackgroundTasks.Where(t => t.Id == taskId && t.Status == BackgroundTaskStatus.Running)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Provider, provider).SetProperty(t => t.Model, model), ct);

    public Task FinishPostProcessingAsync(Guid taskId, string? warning, CancellationToken ct) =>
        db.BackgroundTasks.Where(t => t.Id == taskId && t.Status == BackgroundTaskStatus.Completed && t.PostProcessingPending)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.PostProcessingWarning, warning)
                .SetProperty(t => t.PostProcessingPending, false).SetProperty(t => t.UpdatedAt, DateTime.UtcNow), ct);

    public async Task FinishAsync(
        BackgroundTaskRecord task, BackgroundTaskStatus expectedStatus, string? failureCode,
        string? message, CancellationToken ct, string? candidate = null,
        IReadOnlyList<ChapterDraftValidationDetail>? validation = null, bool postProcessingPending = false)
    {
        if (string.IsNullOrWhiteSpace(candidate)) candidate = null;
        var details = validation is { Count: > 0 } ? JsonSerializer.Serialize(validation) : null;
        var finished = DateTime.UtcNow;
        var status = failureCode == null ? BackgroundTaskStatus.Completed : BackgroundTaskStatus.Failed;
        var progress = status == BackgroundTaskStatus.Completed ? 100 : 0;

        await using var transaction = candidate is null ? null : await db.Database.BeginTransactionAsync(ct);
        var updated = await db.BackgroundTasks.Where(t => t.Id == task.Id && t.Status == expectedStatus)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, status)
                .SetProperty(t => t.Progress, progress)
                .SetProperty(t => t.StatusMessage, status == BackgroundTaskStatus.Completed ? "草稿已保存" : "草稿生成失败")
                .SetProperty(t => t.FinishedAt, finished)
                .SetProperty(t => t.UpdatedAt, finished)
                .SetProperty(t => t.FailureCode, failureCode)
                .SetProperty(t => t.ErrorMessage, message)
                .SetProperty(t => t.PostProcessingPending, postProcessingPending)
                .SetProperty(t => t.CandidateText, candidate)
                .SetProperty(t => t.ValidationDetails, details), ct);

        if (transaction is not null)
        {
            if (updated == 1)
                await db.BackgroundTasks.Where(t => t.ChapterId == task.ChapterId && t.Id != task.Id
                        && t.CreatedAt <= task.CreatedAt && t.CandidateText != null)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.CandidateText, (string?)null), ct);
            await transaction.CommitAsync(ct);
        }
    }

    public Task<List<BackgroundTaskRecord>> FindExpiredAsync(CancellationToken ct)
    {
        var pendingBefore = DateTime.UtcNow - QueueTimeout;
        var runningBefore = DateTime.UtcNow - RunTimeout - RecoveryGrace;
        return db.BackgroundTasks.AsNoTracking()
            .Where(t => t.ChapterId != null && t.TaskType == BackgroundTaskType.ChapterDraftGeneration
                && ((t.Status == BackgroundTaskStatus.Pending && t.CreatedAt < pendingBefore)
                    || (t.Status == BackgroundTaskStatus.Running && t.StartedAt < runningBefore)))
            .OrderBy(t => t.CreatedAt).Take(100).ToListAsync(ct);
    }

    public Task<List<BackgroundTaskRecord>> FindExpiredPostProcessingAsync(CancellationToken ct)
    {
        var before = DateTime.UtcNow - RunTimeout - QueueTimeout;
        return db.BackgroundTasks.AsNoTracking()
            .Where(t => t.ChapterId != null && t.PostProcessingPending && t.FinishedAt < before)
            .OrderBy(t => t.FinishedAt).Take(100).ToListAsync(ct);
    }

    public static ChapterDraftTaskResponse ToResponse(BackgroundTaskRecord task, Guid? reviewId = null) => new(
        task.Id, task.RequestId, task.ChapterId!.Value, task.Status.ToString(), task.Stage, task.ErrorMessage, task.FailureCode,
        task.PostProcessingWarning, task.PostProcessingPending, task.CreatedAt, task.StartedAt, task.FinishedAt,
        task.FinishedAt is { } finished ? (long)(finished - task.CreatedAt).TotalMilliseconds : null,
        task.Provider, task.Model, task.CandidateText is null ? reviewId : task.Id, task.CandidateText,
        task.CandidateText?.Length ?? 0,
        task.ValidationDetails is { } details
            ? JsonSerializer.Deserialize<ChapterDraftValidationDetail[]>(details) ?? []
            : []);
}
