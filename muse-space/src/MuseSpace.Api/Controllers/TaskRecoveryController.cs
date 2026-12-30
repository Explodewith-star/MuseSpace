using System.Security.Claims;
using Hangfire;
using Microsoft.AspNetCore.Mvc;
using MuseSpace.Api.Authorization;
using MuseSpace.Api.Middleware;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Contracts.Common;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Controllers;

/// <summary>统一任务重试/恢复四操作：重查 / 安全重试 / 恢复已存 / 确认失败后重生成。</summary>
[ApiController]
[Route("api/projects/{projectId:guid}/chapters/{chapterId:guid}/generate-draft/tasks/{taskId:guid}/recovery")]
public sealed class TaskRecoveryController(
    MuseSpaceDbContext db, ChapterDraftTracker tracker, IBackgroundJobClient jobs) : ControllerBase
{
    private TaskRecoveryService Service => new(db, tracker, jobs);
    private string Actor => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "author";

    private ActionResult<ApiResponse<TaskRecoveryResponse>> Wrap(TaskRecoveryService.Result r)
        => r.Error is null || r.Body is not null
            ? StatusCode(r.Status, ApiResponse<TaskRecoveryResponse>.Ok(r.Body!))
            : StatusCode(r.Status, ApiResponse<TaskRecoveryResponse>.Fail(r.Error));

    [HttpGet]
    [ProjectAccess]
    [SkipLlmPreference]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<ApiResponse<TaskRecoveryResponse>>> Recheck(
        Guid projectId, Guid chapterId, Guid taskId, CancellationToken ct)
        => Wrap(await Service.RecheckAsync(projectId, chapterId, taskId, Actor, ct));

    [HttpPost("safe-retry")]
    [ProjectAccess]
    [SkipLlmPreference]
    public async Task<ActionResult<ApiResponse<TaskRecoveryResponse>>> SafeRetry(
        Guid projectId, Guid chapterId, Guid taskId, [FromBody] TaskRecoveryRequest? request, CancellationToken ct)
        => Wrap(await Service.SafeRetryAsync(projectId, chapterId, taskId, request ?? new(), Actor, ct));

    [HttpPost("restore-saved")]
    [ProjectAccess]
    [SkipLlmPreference]
    public async Task<ActionResult<ApiResponse<TaskRecoveryResponse>>> RestoreSaved(
        Guid projectId, Guid chapterId, Guid taskId, [FromBody] TaskRecoveryRequest? request, CancellationToken ct)
        => Wrap(await Service.RestoreSavedAsync(projectId, chapterId, taskId, request ?? new(), Actor, ct));

    [HttpPost("confirm-failed-regenerate")]
    [ProjectAccess]
    [SkipLlmPreference]
    public async Task<ActionResult<ApiResponse<TaskRecoveryResponse>>> ConfirmFailedRegenerate(
        Guid projectId, Guid chapterId, Guid taskId, [FromBody] TaskRecoveryRequest? request, CancellationToken ct)
        => Wrap(await Service.ConfirmFailedRegenerateAsync(projectId, chapterId, taskId, request ?? new(), Actor, ct));
}
