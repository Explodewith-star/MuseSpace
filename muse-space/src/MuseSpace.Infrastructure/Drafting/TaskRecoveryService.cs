using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>
/// 统一任务重试/恢复四操作：重查 / 安全重试 / 恢复已存 / 确认失败后重生成。
/// 状态机单向落库 + 幂等键（章节+尝试+输入指纹）+ 乐观锁 + 审计 trace。
/// 只处理普通生成任务；受保护通道（非 ChapterDraftGeneration / DotCloud）拒绝，防绕过回执核对。
/// 永不写 FinalText，定稿不被覆盖。
/// </summary>
public sealed class TaskRecoveryService(MuseSpaceDbContext db, ChapterDraftTracker tracker, IBackgroundJobClient jobs)
{
    public sealed record Result(int Status, TaskRecoveryResponse? Body, string? Error);

    private static string Label(GenerationTaskState s) => s switch
    {
        GenerationTaskState.Queued => "排队中",
        GenerationTaskState.Running => "运行中",
        GenerationTaskState.AwaitingConfirmation => "待确认",
        GenerationTaskState.SavedResult => "已有已存结果",
        GenerationTaskState.FailedRetryable => "失败可重试",
        GenerationTaskState.FailedTerminal => "失败终局",
        _ => "已放弃",
    };

    public static GenerationTaskState Derive(BackgroundTaskRecord t, Chapter? chapter)
    {
        if (Enum.TryParse<GenerationTaskState>(t.RecoveryState, out var stored)) return stored;
        if (t.AbandonedByAuthor) return GenerationTaskState.Abandoned;
        return t.Status switch
        {
            BackgroundTaskStatus.Pending => GenerationTaskState.Queued,
            BackgroundTaskStatus.Running => GenerationTaskState.Running,
            BackgroundTaskStatus.Completed => GenerationTaskState.SavedResult,
            _ => !string.IsNullOrWhiteSpace(t.CandidateText) || (chapter?.LastDraftTaskId == t.Id && !string.IsNullOrWhiteSpace(chapter.DraftText))
                ? GenerationTaskState.AwaitingConfirmation
                : GenerationTaskState.FailedRetryable,
        };
    }

    private static bool HasSaved(BackgroundTaskRecord t, Chapter? chapter)
        => !string.IsNullOrWhiteSpace(t.CandidateText)
           || (chapter?.LastDraftTaskId == t.Id && !string.IsNullOrWhiteSpace(chapter.DraftText));

    private static string InputFingerprint(Chapter chapter)
    {
        var raw = string.Join("\n", chapter.Goal ?? "", chapter.Summary ?? "",
            string.Join(",", chapter.MustIncludePoints), chapter.TargetWordCountMin, chapter.TargetWordCountMax);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..16].ToLowerInvariant();
    }

    public static string IdempotencyKeyFor(Guid chapterId, int attempt, Chapter chapter)
        => $"{chapterId:N}:{attempt}:{InputFingerprint(chapter)}";

    private TaskRecoveryResponse Body(BackgroundTaskRecord t, Chapter? chapter, string message, Guid? newTaskId = null)
    {
        var state = Derive(t, chapter);
        var ordinary = t.TaskType == BackgroundTaskType.ChapterDraftGeneration && t.Provider != "DotCloud";
        return new TaskRecoveryResponse
        {
            TaskId = t.Id, NewTaskId = newTaskId, State = state.ToString(), StateLabel = Label(state),
            AttemptNumber = t.AttemptNumber, RowVersion = t.RecoveryRowVersion,
            IdempotencyKey = t.IdempotencyKey, HasSavedResult = HasSaved(t, chapter),
            CanRecheck = true,
            CanSafeRetry = ordinary && state == GenerationTaskState.FailedRetryable,
            CanRestoreSaved = ordinary && HasSaved(t, chapter) && state != GenerationTaskState.Abandoned,
            CanConfirmFailedRegenerate = ordinary && state is GenerationTaskState.FailedRetryable or GenerationTaskState.AwaitingConfirmation,
            Message = message, TraceJson = t.RecoveryTraceJson,
        };
    }

    private async Task<(BackgroundTaskRecord? Task, Chapter? Chapter, Result? Error)> LoadAsync(
        Guid projectId, Guid chapterId, Guid taskId, CancellationToken ct)
    {
        var task = await db.BackgroundTasks.SingleOrDefaultAsync(t => t.Id == taskId
            && t.StoryProjectId == projectId && t.ChapterId == chapterId, ct);
        if (task is null) return (null, null, new Result(404, null, "生成任务不存在"));
        if (task.TaskType != BackgroundTaskType.ChapterDraftGeneration || task.Provider == "DotCloud")
            return (null, null, new Result(409, null, "受保护通道任务不走四操作，请核对原任务回执。"));
        var chapter = await db.Chapters.SingleOrDefaultAsync(c => c.Id == chapterId && c.StoryProjectId == projectId, ct);
        if (chapter is null) return (null, null, new Result(404, null, "章节不存在"));
        return (task, chapter, null);
    }

    /// <summary>状态转移落库：单向校验 + 乐观锁 + 审计 trace。返回 false=冲突/非法。</summary>
    private async Task<bool> TransitionAsync(BackgroundTaskRecord task, GenerationTaskState to,
        string op, string actor, int? expectedRowVersion, CancellationToken ct, bool abandon = false)
    {
        var from = Derive(task, null);
        if (!GenerationTaskStateMachine.CanTransition(from, to)) return false;
        var expected = expectedRowVersion ?? task.RecoveryRowVersion;
        var trace = AppendTrace(task.RecoveryTraceJson, op, actor, from, to);
        var updated = await db.BackgroundTasks
            .Where(t => t.Id == task.Id && t.RecoveryRowVersion == expected)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.RecoveryState, to.ToString())
                .SetProperty(t => t.RecoveryRowVersion, expected + 1)
                .SetProperty(t => t.RecoveryTraceJson, trace)
                .SetProperty(t => t.AbandonedByAuthor, t => abandon || t.AbandonedByAuthor)
                .SetProperty(t => t.UpdatedAt, DateTime.UtcNow), ct);
        if (updated != 1) return false;
        task.RecoveryState = to.ToString(); task.RecoveryRowVersion = expected + 1;
        task.RecoveryTraceJson = trace; if (abandon) task.AbandonedByAuthor = true;
        db.Entry(task).State = EntityState.Detached;
        return true;
    }

    private static string AppendTrace(string? existing, string op, string actor, GenerationTaskState from, GenerationTaskState to)
    {
        var list = new List<JsonElement>();
        if (!string.IsNullOrWhiteSpace(existing))
        {
            try { list = JsonSerializer.Deserialize<List<JsonElement>>(existing) ?? []; } catch { list = []; }
        }
        var entry = JsonSerializer.SerializeToElement(new
        {
            at = DateTime.UtcNow.ToString("o"), actor, op, from = from.ToString(), to = to.ToString(),
        });
        list.Add(entry);
        return JsonSerializer.Serialize(list);
    }

    /// <summary>重查状态：只读刷新，首次把推导状态落库。</summary>
    public async Task<Result> RecheckAsync(Guid projectId, Guid chapterId, Guid taskId, string actor, CancellationToken ct)
    {
        var (task, chapter, error) = await LoadAsync(projectId, chapterId, taskId, ct);
        if (error is not null) return error;
        if (task!.RecoveryState is null)
            await TransitionAsync(task, Derive(task, chapter), "recheck", actor, null, ct);
        return new Result(200, Body(task, chapter, $"当前状态：{Label(Derive(task, chapter))}"), null);
    }

    /// <summary>恢复已存结果：候选文本提升为当前草稿，永不触碰定稿。重复调用幂等。</summary>
    public async Task<Result> RestoreSavedAsync(Guid projectId, Guid chapterId, Guid taskId,
        TaskRecoveryRequest request, string actor, CancellationToken ct)
    {
        var (task, chapter, error) = await LoadAsync(projectId, chapterId, taskId, ct);
        if (error is not null) return error;
        if (!HasSaved(task!, chapter))
            return new Result(409, Body(task!, chapter, "该任务没有已存结果可恢复。"), "该任务没有已存结果可恢复。");
        if (!string.IsNullOrWhiteSpace(task!.CandidateText)
            && !(chapter!.LastDraftTaskId == task.Id && chapter.DraftText == task.CandidateText))
        {
            chapter!.DraftText = task.CandidateText;
            chapter.LastDraftTaskId = task.Id;
            await db.SaveChangesAsync(ct);
            db.Entry(chapter).State = EntityState.Detached;
        }
        var state = Derive(task, chapter);
        if (state != GenerationTaskState.SavedResult)
        {
            if (!await TransitionAsync(task, GenerationTaskState.SavedResult, "restore-saved", actor, request.ExpectedRowVersion, ct))
                return new Result(409, null, "状态已变化（乐观锁冲突或非法转移），请重查后再试。");
        }
        return new Result(200, Body(task, chapter, "已恢复已存结果为当前草稿，定稿未动。"), null);
    }

    private async Task<Result> StartNewAttemptAsync(Guid projectId, Guid chapterId, BackgroundTaskRecord old,
        Chapter chapter, string actor, CancellationToken ct, string op)
    {
        var attempt = old.AttemptNumber + 1;
        var key = IdempotencyKeyFor(chapterId, attempt, chapter);
        // 幂等查重：同键任务已存在则直接返回，不重复调用模型
        var existing = await db.BackgroundTasks.AsNoTracking()
            .SingleOrDefaultAsync(t => t.IdempotencyKey == key, ct);
        if (existing is not null)
            return new Result(200, Body(existing, chapter, "相同尝试已存在，已返回原任务，未重复生成。", existing.Id), null);

        var requestId = Guid.NewGuid();
        var (task, created) = await tracker.CreateAsync(chapter, old.UserId, requestId, ct);
        if (!created)
            return new Result(409, Body(task, chapter, "本章已有未决任务，请先重查原任务。"), "本章已有未决任务，请先重查原任务。");
        await db.BackgroundTasks.Where(t => t.Id == task.Id).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.IdempotencyKey, key)
            .SetProperty(t => t.AttemptNumber, attempt)
            .SetProperty(t => t.RecoveryState, GenerationTaskState.Queued.ToString())
            .SetProperty(t => t.RecoveryTraceJson, AppendTrace(null, op, actor, GenerationTaskState.Queued, GenerationTaskState.Queued)), ct);
        task.IdempotencyKey = key; task.AttemptNumber = attempt; task.RecoveryState = "Queued";
        try
        {
            var jobId = jobs.Enqueue<ChapterDraftJob>(j => j.ExecuteTrackedAsync(task.Id, projectId, chapterId, null, CancellationToken.None));
            await tracker.SetJobIdAsync(task.Id, jobId, CancellationToken.None);
        }
        catch (Exception)
        {
            await tracker.FinishAsync(task, BackgroundTaskStatus.Pending, "ENQUEUE_FAILED", "排队回执未确认。请重查原任务。", CancellationToken.None);
            return new Result(503, Body(task, chapter, "新尝试入队未确认，请重查。", task.Id), "新尝试入队未确认，请重查。");
        }
        return new Result(202, Body(task, chapter, $"已开始第 {attempt} 次尝试。", task.Id), null);
    }

    /// <summary>安全重试：仅失败可重试且无已存结果；有已存结果直接恢复，不重复调用模型。</summary>
    public async Task<Result> SafeRetryAsync(Guid projectId, Guid chapterId, Guid taskId,
        TaskRecoveryRequest request, string actor, CancellationToken ct)
    {
        var (task, chapter, error) = await LoadAsync(projectId, chapterId, taskId, ct);
        if (error is not null) return error;
        if (HasSaved(task!, chapter))
            return await RestoreSavedAsync(projectId, chapterId, taskId, request, actor, ct);
        var state = Derive(task!, chapter);
        if (state != GenerationTaskState.FailedRetryable)
            return new Result(409, Body(task!, chapter, $"当前状态「{Label(state)}」不能安全重试。"), $"当前状态「{Label(state)}」不能安全重试。");
        // 重复点击：同幂等键的新尝试已存在则返回它
        var key = request.IdempotencyKey ?? IdempotencyKeyFor(chapterId, task!.AttemptNumber + 1, chapter!);
        var dup = await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t => t.IdempotencyKey == key, ct);
        if (dup is not null)
            return new Result(200, Body(dup, chapter, "重试已提交，返回原新尝试，未重复生成。", dup.Id), null);
        if (!await TransitionAsync(task!, GenerationTaskState.Abandoned, "safe-retry", actor, request.ExpectedRowVersion, ct, abandon: true))
            return new Result(409, null, "状态已变化（乐观锁冲突或重复点击），请重查后再试。");
        return await StartNewAttemptAsync(projectId, chapterId, task!, chapter!, actor, ct, "safe-retry");
    }

    /// <summary>确认失败后重生成：必须二次确认；旧任务终局归档（候选可读），新开尝试，定稿不覆盖。</summary>
    public async Task<Result> ConfirmFailedRegenerateAsync(Guid projectId, Guid chapterId, Guid taskId,
        TaskRecoveryRequest request, string actor, CancellationToken ct)
    {
        if (!request.Confirm)
            return new Result(400, null, "重生成需要二次确认（confirm=true），旧结果将归档保留。");
        var (task, chapter, error) = await LoadAsync(projectId, chapterId, taskId, ct);
        if (error is not null) return error;
        var state = Derive(task!, chapter);
        if (state is not (GenerationTaskState.FailedRetryable or GenerationTaskState.AwaitingConfirmation))
            return new Result(409, Body(task!, chapter, $"当前状态「{Label(state)}」不能确认失败重生成。"), $"当前状态「{Label(state)}」不能确认失败重生成。");
        if (!await TransitionAsync(task!, GenerationTaskState.FailedTerminal, "confirm-failed-regenerate", actor, request.ExpectedRowVersion, ct, abandon: true))
            return new Result(409, null, "状态已变化（乐观锁冲突或重复点击），请重查后再试。");
        return await StartNewAttemptAsync(projectId, chapterId, task!, chapter!, actor, ct, "confirm-failed-regenerate");
    }
}
