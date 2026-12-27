using System.Text.Json;
using Hangfire;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Api.Authorization;
using MuseSpace.Api.Middleware;
using MuseSpace.Api.Services;
using MuseSpace.Contracts.Common;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Infrastructure.Llm;

namespace MuseSpace.Api.Controllers;

public sealed partial class FirstCaseNativeDraftController
{
    private NativeFirstCaseApproval ReadSyntheticRetry(Guid owner, Guid project, NativeFirstCaseScope.Target target)
    {
        var approval = NativeFirstCaseApproval.ReadConfigured(LocalDotPhases.ReadScope());
        if (!approval.IsSyntheticRetry || !MatchesTarget(approval.Binding, owner, project, target) ||
            !NativeFirstCaseApproval.IsSyntheticRetryDatabase(db.Database.GetConnectionString()))
            throw new LocalDotHoldException();
        return approval;
    }

    private async Task<Status> DescribeSyntheticRetryAsync(Guid owner, Guid project, NativeFirstCaseScope.Target target,
        NativeFirstCaseApproval approval, BackgroundTaskRecord? task, CancellationToken ct)
    {
        if (task is null || !approval.MatchesTask(task))
            return Describe(owner, project, target, "held", approval.ActiveBinding);
        var saved = task.Status == BackgroundTaskStatus.Completed && target.Chapter.LastDraftTaskId == task.Id &&
            await PublicationStatus(owner, target.Chapter, ct) == "draftSaved";
        var state = saved ? "draftSaved" : task.Status switch
        {
            BackgroundTaskStatus.Pending when task.HangfireJobId is not null => "pending",
            BackgroundTaskStatus.Running when NativeFirstCaseApproval.IsActiveSyntheticWorker(task.Id) => "running",
            _ => "held"
        };
        return Describe(owner, project, target, state, approval.ActiveBinding);
    }

    [HttpGet("retry")]
    [SkipLlmPreference]
    public async Task<ActionResult<ApiResponse<Status>>> GetSyntheticRetry(Guid projectId, Guid chapterId, CancellationToken ct)
    {
        if (!NativeFirstCaseApproval.SyntheticRetryConfigured)
            return NotFound(ApiResponse<Status>.Fail("首案合成尝试未开放。"));
        if (!ProjectRequesterIdentity.TryRead(User, out var who) || who is not Guid owner)
            return Unauthorized(ApiResponse<Status>.Fail("请使用本项目个人账号。"));
        var target = await Target(owner, projectId, chapterId, ct);
        if (target is null) return NotFound(ApiResponse<Status>.Fail("非本机首案范围。"));
        try
        {
            var approval = ReadSyntheticRetry(owner, projectId, target);
            var pin = approval.ActiveBinding;
            if (Request.Query.Count != 0 && (Request.Query.Count != 1 ||
                !Request.Query.TryGetValue("requestId", out var values) || values.Count != 1 ||
                !Guid.TryParseExact(values[0], "D", out var requestId) || requestId != pin.RequestId))
                return Conflict(ApiResponse<Status>.Fail("仅查询已绑定的新尝试编号。"));
            var task = await FindNativeRequest(owner, projectId, chapterId, pin.RequestId, ct);
            if (task is not null || approval.SyntheticRetryOccupied() || Request.Query.Count != 0)
                return Ok(ApiResponse<Status>.Ok(
                    await DescribeSyntheticRetryAsync(owner, projectId, target, approval, task, ct)));
            var ready = await approval.VerifySyntheticRetryAsync(db, tasks, ct) is { } chapter &&
                await approval.VerifyContinuationPreflightAsync(chapter, templates, renderer, tokens, ct);
            return Ok(ApiResponse<Status>.Ok(Describe(owner, projectId, target, ready ? "ready" : "held", pin)));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && SyntheticRetryHold(ex))
        { return Ok(ApiResponse<Status>.Ok(Describe(owner, projectId, target, "held"))); }
    }

    [HttpPost("retry")]
    [SkipLlmPreference]
    [RequestSizeLimit(1024)]
    public async Task<ActionResult<ApiResponse<Status>>> SubmitSyntheticRetry(Guid projectId, Guid chapterId,
        [FromBody] JsonElement body, CancellationToken ct)
    {
        if (!NativeFirstCaseApproval.SyntheticRetryConfigured)
            return NotFound(ApiResponse<Status>.Fail("首案合成尝试未开放。"));
        if (!ProjectRequesterIdentity.TryRead(User, out var who) || who is not Guid owner)
            return Unauthorized(ApiResponse<Status>.Fail("请使用本项目个人账号。"));
        if (Request.Query.Count != 0 || !TrySubmission(body, out var submitted) || submitted is null)
            return UnprocessableEntity(ApiResponse<Status>.Fail("只接受已批准的新尝试编号与版本。"));
        try
        {
            BackgroundTaskRecord newTask;
            NativeFirstCaseApproval approval;
            NativeFirstCaseScope.Target target;
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""SELECT "Id" FROM chapters WHERE "Id" = {chapterId} AND "StoryProjectId" = {projectId} FOR UPDATE""", ct);
                var authorized = await Target(owner, projectId, chapterId, ct);
                if (authorized is null) return NotFound(ApiResponse<Status>.Fail("非本机首案范围。"));
                target = authorized;
                approval = ReadSyntheticRetry(owner, projectId, target);
                var pin = approval.ActiveBinding;
                if (submitted != new Submission(pin.RunId, pin.RequestId, pin.TaskId, pin.ChapterVersion, pin.ApprovalSha256))
                    return Conflict(ApiResponse<Status>.Fail("新尝试批准绑定不匹配。"));
                var existing = await FindNativeRequest(owner, projectId, chapterId, pin.RequestId, ct);
                if (existing is not null && approval.MatchesTask(existing))
                    return Accepted(ApiResponse<Status>.Ok(
                        await DescribeSyntheticRetryAsync(owner, projectId, target, approval, existing, ct)));
                if (existing is not null || approval.SyntheticRetryOccupied() ||
                    await approval.VerifySyntheticRetryAsync(db, tasks, ct) is not { } chapter ||
                    !await approval.VerifyContinuationPreflightAsync(chapter, templates, renderer, tokens, ct))
                    return Conflict(ApiResponse<Status>.Fail("新尝试尚不能确认，请按原编号核查。"));

                approval.SealSyntheticRetry();
                newTask = new BackgroundTaskRecord
                {
                    Id = pin.TaskId, RequestId = pin.RequestId, UserId = owner, StoryProjectId = projectId,
                    ChapterId = chapterId, ChapterVersion = pin.ChapterVersion,
                    TaskType = BackgroundTaskType.ChapterDraftGeneration, Status = BackgroundTaskStatus.Pending,
                    Provider = LocalDotPhases.Provider, Title = "合成首案写手新尝试"
                };
                db.BackgroundTasks.Add(newTask);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }

            // Only the request that performed both the seal and row insert crosses this boundary.
            // Nothing retries enqueue when its outcome or the response is unknown.
            var active = approval.ActiveBinding;
            var job = jobs.Enqueue<ChapterDraftJob>(x => x.ExecuteNativeFirstCaseAsync(newTask.Id, projectId,
                chapterId, active.RunId, active.ApprovalSha256, CancellationToken.None));
            if (string.IsNullOrWhiteSpace(job)) throw new LocalDotHoldException();
            await tasks.SetJobIdAsync(newTask.Id, job, CancellationToken.None);
            return Accepted(ApiResponse<Status>.Ok(Describe(owner, projectId, target, "pending", active)));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && SyntheticRetryHold(ex))
        { return Conflict(ApiResponse<Status>.Fail("新尝试状态待核，仅查询该编号。")); }
    }

    private static bool SyntheticRetryHold(Exception ex) => ex is LocalDotHoldException or JsonException or IOException or
        UnauthorizedAccessException or System.Data.Common.DbException or DbUpdateException or InvalidOperationException;
}
