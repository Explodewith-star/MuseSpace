using Microsoft.AspNetCore.Mvc;
using MuseSpace.Application.Services.Story;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Contracts.Suggestions;
using MuseSpace.Contracts.Common;
using Hangfire;
using MuseSpace.Infrastructure.Jobs;
using System.Security.Claims;
using MuseSpace.Api.Authorization;
using MuseSpace.Api.Middleware;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;
using System.Diagnostics;
using System.Text.Json;
using MuseSpace.Infrastructure.Persistence;
using MuseSpace.Application.Drafting.Pipeline;

namespace MuseSpace.Api.Controllers;

[ApiController]
[Route("api/projects/{projectId:guid}/chapters")]
public class ChaptersController : ControllerBase
{
    private readonly ChapterAppService _service;
    private readonly IBackgroundJobClient _backgroundJobs;
    private readonly ChapterDraftTracker _draftTasks;
    private readonly ILogger<ChaptersController> _logger;

    public ChaptersController(ChapterAppService service, IBackgroundJobClient backgroundJobs,
        ChapterDraftTracker draftTasks, ILogger<ChaptersController> logger)
    {
        _service = service;
        _backgroundJobs = backgroundJobs;
        _draftTasks = draftTasks;
        _logger = logger;
    }

    private Guid? CurrentUserId =>
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    [HttpPost]
    public async Task<ActionResult<ApiResponse<ChapterResponse>>> Create(
        Guid projectId, [FromBody] CreateChapterRequest request, CancellationToken cancellationToken)
    {
        var result = await _service.CreateAsync(projectId, request, cancellationToken);
        return Ok(ApiResponse<ChapterResponse>.Ok(result));
    }

    [HttpGet]
    [ProjectAccess]
    public async Task<ActionResult<ApiResponse<List<ChapterResponse>>>> GetAll(
        Guid projectId,
        [FromQuery] Guid? storyOutlineId,
        CancellationToken cancellationToken)
    {
        var result = await _service.GetByProjectAsync(projectId, storyOutlineId, cancellationToken);
        return Ok(ApiResponse<List<ChapterResponse>>.Ok(result));
    }

    [HttpGet("{chapterId:guid}")]
    [ProjectAccess]
    [SkipLlmPreference]
    public async Task<ActionResult<ApiResponse<ChapterResponse>>> GetById(
        Guid projectId, Guid chapterId, CancellationToken cancellationToken)
    {
        var start = Stopwatch.GetTimestamp();
        var result = await _service.GetByIdAsync(projectId, chapterId, cancellationToken);
        Response.Headers.Append("Server-Timing",
            FormattableString.Invariant($"chapter;dur={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1}"));
        if (result is null) return NotFound(ApiResponse<ChapterResponse>.Fail("Chapter not found"));
        return Ok(ApiResponse<ChapterResponse>.Ok(result));
    }

    [HttpDelete("{chapterId:guid}")]
    public async Task<ActionResult<ApiResponse<bool>>> Delete(
        Guid projectId, Guid chapterId, CancellationToken cancellationToken)
    {
        var deleted = await _service.DeleteAsync(projectId, chapterId, cancellationToken);
        if (!deleted) return NotFound(ApiResponse<bool>.Fail("Chapter not found"));
        return Ok(ApiResponse<bool>.Ok(true));
    }

    /// <summary>批量删除章节（级联删除关联 Scene / 草稿 / 定稿）。</summary>
    [HttpPost("batch-delete")]
    public async Task<ActionResult<ApiResponse<int>>> BatchDelete(
        Guid projectId, [FromBody] BatchDeleteChaptersRequest request, CancellationToken cancellationToken)
    {
        var count = await _service.BatchDeleteAsync(projectId, request.ChapterIds, cancellationToken);
        return Ok(ApiResponse<int>.Ok(count));
    }

    /// <summary>
    /// 批量重排章节编号，按请求中 ChapterIds 顺序赋值 Number（默认从 1 起）。
    /// 用于消除删除章节后编号出现空洞的情况。
    /// </summary>
    [HttpPost("batch-reorder")]
    public async Task<ActionResult<ApiResponse<int>>> BatchReorder(
        Guid projectId, [FromBody] BatchReorderChaptersRequest request, CancellationToken cancellationToken)
    {
        var count = request.StoryOutlineId.HasValue
            ? await _service.BatchReorderAsync(
                projectId, request.StoryOutlineId.Value, request.ChapterIds, request.StartNumber, cancellationToken)
            : await _service.BatchReorderAsync(
                projectId, request.ChapterIds, request.StartNumber, cancellationToken);
        return Ok(ApiResponse<int>.Ok(count));
    }

    [HttpPut("{chapterId:guid}")]
    public async Task<ActionResult<ApiResponse<ChapterResponse>>> Update(
        Guid projectId, Guid chapterId, [FromBody] UpdateChapterRequest request, CancellationToken cancellationToken)
    {
        var result = await _service.UpdateAsync(projectId, chapterId, request, cancellationToken);
        if (result is null) return NotFound(ApiResponse<ChapterResponse>.Fail("Chapter not found"));
        return Ok(ApiResponse<ChapterResponse>.Ok(result));
    }

    /// <summary>触发本章节自动规划（写回 Conflict/EmotionCurve/KeyCharacterIds/MustIncludePoints）。</summary>
    [HttpPost("{chapterId:guid}/auto-plan")]
    public ActionResult<ApiResponse<string>> AutoPlan(Guid projectId, Guid chapterId)
    {
        var userId = CurrentUserId;
        _backgroundJobs.Enqueue<ChapterAutoPlanJob>(
            job => job.ExecuteAsync(projectId, chapterId, userId));
        return Ok(ApiResponse<string>.Ok("已提交章节自动规划任务"));
    }

    /// <summary>触发本章节草稿生成（基于章节计划字段）。</summary>
    [HttpPost("{chapterId:guid}/generate-draft")]
    [ProjectAccess]
    public async Task<ActionResult<ApiResponse<ChapterDraftTaskResponse>>> GenerateDraft(
        Guid projectId,
        Guid chapterId,
        [FromBody] GenerateChapterDraftRequest? request,
        CancellationToken ct)
    {
        if (await _draftTasks.HasProtectedSubmissionConflictAsync(projectId, chapterId, request?.RequestId, ct))
            return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail("本章已有不兼容的生成任务或请求编号。"));

        var chapter = await _draftTasks.ReadChapterAsync(projectId, chapterId, ct);
        if (chapter is null)
            return NotFound(ApiResponse<ChapterDraftTaskResponse>.Fail("章节不存在"));
        if (string.IsNullOrWhiteSpace(chapter.Goal) || chapter.Number <= 0)
            return UnprocessableEntity(ApiResponse<ChapterDraftTaskResponse>.Fail(
                string.IsNullOrWhiteSpace(chapter.Goal) ? "请先填写并保存本章目标。" : "请先设置有效的章节编号。"));

        if (request?.HasReservedContinuitySourcePolicy == true)
            return UnprocessableEntity(ApiResponse<ChapterDraftTaskResponse>.Fail(
                "普通生成不接受承接策略字段；空白首章请明确调用受保护入口。"));

        var (task, created) = await _draftTasks.CreateAsync(chapter, CurrentUserId, request?.RequestId, ct);
        // Persisted task type is authoritative even if the protected approval is revoked.
        if (task.TaskType != BackgroundTaskType.ChapterDraftGeneration)
            return Conflict(ApiResponse<ChapterDraftTaskResponse>.Fail("本章已有不兼容的生成任务或请求编号。"));
        if (created)
        {
            string? jobId = null;
            try
            {
                jobId = _backgroundJobs.Enqueue<ChapterDraftJob>(
                    job => job.ExecuteTrackedAsync(task.Id, projectId, chapterId, request, CancellationToken.None));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Enqueue failed for chapter draft task {TaskId}", task.Id);
                await _draftTasks.FinishAsync(task, BackgroundTaskStatus.Pending,
                    "ENQUEUE_FAILED", "生成任务未能入队，请重试。", CancellationToken.None);
            }
            if (jobId is not null)
            {
                try
                {
                    await _draftTasks.SetJobIdAsync(task.Id, jobId, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not link Hangfire job {JobId} to draft task {TaskId}", jobId, task.Id);
                }
            }
            task = await _draftTasks.FindAsync(projectId, chapterId, task.Id, ct) ?? task;
        }

        return Accepted(ApiResponse<ChapterDraftTaskResponse>.Ok(ChapterDraftTracker.ToResponse(task)));
    }

    [HttpPost("{chapterId:guid}/generate-blank-first-chapter-v1")]
    [ProjectAccess]
    public IActionResult GenerateBlankFirstChapterV1()
        => StatusCode(StatusCodes.Status410Gone,
            ApiResponse<BlankFirstChapterDraftSubmission>.Fail("旧版入口缺少固定批准资料，不接受空白首章请求。"));

    // New route and task are bound by server approval; request data cannot provide the trusted pin.
    [HttpPost("{chapterId:guid}/generate-blank-first-chapter-v2")]
    [ProjectAccess]
    public async Task<ActionResult<ApiResponse<BlankFirstChapterDraftSubmission>>> GenerateBlankFirstChapterV2(
        Guid projectId, Guid chapterId, [FromBody] JsonElement request,
        [FromServices] MuseSpaceDbContext db, CancellationToken ct)
    {
        const int policyVersion = 2;
        if (!TryGetProtectedDraftRequestId(request, out var requestId))
            return UnprocessableEntity(ApiResponse<BlankFirstChapterDraftSubmission>.Fail(
                "空白首章请求只接受一个不重复的 requestId（非空 UUID）。"));

        var approved = ApprovedBlankFirstChapter.ReadConfigured();
        if (approved is null || User.Identity?.IsAuthenticated != true ||
            !approved.MatchesAdmission(CurrentUserId, projectId, chapterId, requestId))
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                ApiResponse<BlankFirstChapterDraftSubmission>.Fail("空白首章没有匹配的固定批准资料，未提交。"));
        if (!await approved.TargetMatchesAsync(db, ct))
            return UnprocessableEntity(ApiResponse<BlankFirstChapterDraftSubmission>.Fail(
                "空白首章作者、章或大纲已变化，未提交。"));

        var (task, created) = await _draftTasks.CreateAsync(approved.TaskChapter(), CurrentUserId, requestId, ct, approved.TaskId);
        if (!created)
            return Conflict(ApiResponse<BlankFirstChapterDraftSubmission>.Fail(
                "未新建空白首章任务：已有任务或请求编号已用。请核实原任务，不要自动改走普通生成或更换请求编号重提。"));

        string jobId;
        try
        {
            jobId = _backgroundJobs.Enqueue<ChapterDraftJob>(
                job => job.ExecuteApprovedBlankFirstChapterV2Async(task.Id, projectId, chapterId,
                    approved.RunId, approved.Sha256, CancellationToken.None));
            if (string.IsNullOrWhiteSpace(jobId)) throw new InvalidOperationException("Missing queue receipt.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Enqueue failed for protected draft task {TaskId}", task.Id);
            await _draftTasks.FinishAsync(task, BackgroundTaskStatus.Pending, "ENQUEUE_FAILED",
                "空白首章任务未确认入队，请核实原任务。", CancellationToken.None);
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                ApiResponse<BlankFirstChapterDraftSubmission>.Fail("空白首章任务未确认入队。"));
        }
        try
        {
            await _draftTasks.SetJobIdAsync(task.Id, jobId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not link Hangfire job {JobId} to protected draft task {TaskId}", jobId, task.Id);
        }

        task = await _draftTasks.FindAsync(projectId, chapterId, task.Id, ct) ?? task;
        return Accepted(ApiResponse<BlankFirstChapterDraftSubmission>.Ok(
            new(policyVersion, ChapterContract.BlankFirstChapter, false, ChapterDraftTracker.ToResponse(task))));
    }

    [HttpPost("{chapterId:guid}/generate-selected-continuation-v1")]
    [ProjectAccess]
    public async Task<ActionResult<ApiResponse<SelectedContinuationSubmission>>> GenerateSelectedContinuationV1(
        Guid projectId, Guid chapterId, [FromBody] JsonElement request,
        [FromServices] MuseSpaceDbContext db, CancellationToken ct)
    {
        if (!TryGetProtectedDraftRequestId(request, out var requestId))
            return UnprocessableEntity(ApiResponse<SelectedContinuationSubmission>.Fail(
                "所选前稿承接只接受一个不重复的 requestId（非空 UUID）。"));

        var approved = ApprovedSelectedChapterTwo.ReadConfigured();
        if (approved is null || User.Identity?.IsAuthenticated != true ||
            !approved.MatchesAdmission(CurrentUserId, projectId, chapterId, requestId))
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                ApiResponse<SelectedContinuationSubmission>.Fail("第二章没有匹配的固定选择授权，未提交。"));
        if (await approved.VerifySelectionAsync(_draftTasks, db, ct) is null)
            return UnprocessableEntity(ApiResponse<SelectedContinuationSubmission>.Fail(
                "所选前稿缺失、过期、任务或版本不匹配，未提交。"));

        var (task, created) = await _draftTasks.CreateAsync(approved.TaskChapter(), CurrentUserId, requestId, ct,
            approved.TaskId, BackgroundTaskType.ApprovedSelectedChapterDraft);
        if (!created)
            return Conflict(ApiResponse<SelectedContinuationSubmission>.Fail(
                "已有任务或请求编号已用。请核实原任务，不要改走普通续写。"));
        string jobId;
        try
        {
            jobId = _backgroundJobs.Enqueue<ChapterDraftJob>(
                job => job.ExecuteApprovedSelectedChapterTwoV1Async(task.Id, projectId, chapterId,
                    approved.RunId, approved.Sha256, CancellationToken.None));
            if (string.IsNullOrWhiteSpace(jobId)) throw new InvalidOperationException("Missing queue receipt.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Enqueue failed for selected continuation task {TaskId}", task.Id);
            await _draftTasks.FinishAsync(task, BackgroundTaskStatus.Pending, "ENQUEUE_FAILED",
                "第二章任务未确认入队。", CancellationToken.None);
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                ApiResponse<SelectedContinuationSubmission>.Fail("第二章任务未确认入队。"));
        }
        try
        {
            await _draftTasks.SetJobIdAsync(task.Id, jobId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not link selected continuation job {JobId} to task {TaskId}", jobId, task.Id);
        }
        task = await _draftTasks.FindAsync(projectId, chapterId, task.Id, ct) ?? task;
        return Accepted(ApiResponse<SelectedContinuationSubmission>.Ok(
            new(1, ChapterContract.ApprovedCh2Predecessor, false, ChapterDraftTracker.ToResponse(task))));
    }

    private static bool TryGetProtectedDraftRequestId(JsonElement request, out Guid requestId)
    {
        requestId = Guid.Empty;
        if (request.ValueKind != JsonValueKind.Object) return false;
        foreach (var field in request.EnumerateObject())
        {
            // JSON element enumeration retains duplicate fields. Require exact wire schema.
            if (requestId != Guid.Empty || !field.NameEquals("requestId") ||
                field.Value.ValueKind != JsonValueKind.String || !field.Value.TryGetGuid(out requestId) ||
                requestId == Guid.Empty)
                return false;
        }
        return requestId != Guid.Empty;
    }

    [HttpGet("{chapterId:guid}/generate-draft")]
    [ProjectAccess]
    [SkipLlmPreference]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<ApiResponse<ChapterDraftTaskResponse?>>> GetDraftGeneration(
        Guid projectId, Guid chapterId, [FromQuery] Guid? taskId, CancellationToken ct)
    {
        var task = await _draftTasks.FindAsync(projectId, chapterId, taskId, ct);
        if (task is null && taskId.HasValue)
            return NotFound(ApiResponse<ChapterDraftTaskResponse?>.Fail("生成任务不存在"));

        return Ok(ApiResponse<ChapterDraftTaskResponse?>.Ok(
            task is null ? null : ChapterDraftTracker.ToResponse(task)));
    }

    [HttpGet("{chapterId:guid}/generate-draft/checks")]
    [ProjectAccess]
    [SkipLlmPreference]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<ApiResponse<List<AgentSuggestionResponse>>>> GetDraftChecks(
        Guid projectId, Guid chapterId, CancellationToken ct)
        => Ok(ApiResponse<List<AgentSuggestionResponse>>.Ok(await _draftTasks.ReadChecksAsync(projectId, chapterId, ct)));

    [HttpGet("{chapterId:guid}/generate-draft/runs")]
    [ProjectAccess]
    [SkipLlmPreference]
    public async Task<ActionResult<ApiResponse<ChapterDraftRunPage>>> ListDraftRuns(
        Guid projectId, Guid chapterId, [FromQuery] int? offset, CancellationToken ct, [FromQuery] MuseSpace.Domain.Enums.BackgroundTaskStatus? status = null)
    {
        var runs = await _draftTasks.ListRunsAsync(projectId, chapterId, offset ?? 0, ct, status);
        return Ok(ApiResponse<ChapterDraftRunPage>.Ok(runs));
    }

    [HttpGet("{chapterId:guid}/generate-draft/runs/{taskId:guid}")]
    [ProjectAccess]
    [SkipLlmPreference]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<ApiResponse<ChapterDraftTraceDetails>>> GetDraftTrace(
        Guid projectId, Guid chapterId, Guid taskId, CancellationToken ct)
    {
        // Trial trace is private even if a project's current sharing scope has changed.
        var actor = ProjectRequesterIdentity.TryRead(User, out var authenticated) ? authenticated : null;
        var details = await _draftTasks.ReadTraceAsync(projectId, chapterId, taskId, ct, actor);
        return details is null
            ? NotFound(ApiResponse<ChapterDraftTraceDetails>.Fail("生成任务不存在"))
            : Ok(ApiResponse<ChapterDraftTraceDetails>.Ok(details));
    }

    /// <summary>触发本章节草稿修改（基于用户指令对已有草稿进行重写）。</summary>
    [HttpPost("{chapterId:guid}/revise-draft")]
    public ActionResult<ApiResponse<string>> ReviseDraft(
        Guid projectId,
        Guid chapterId,
        [FromBody] ReviseDraftRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Instruction))
            return BadRequest(ApiResponse<string>.Fail("修改说明不能为空"));
        var userId = CurrentUserId;
        _backgroundJobs.Enqueue<ChapterDraftRevisionJob>(
            job => job.ExecuteAsync(projectId, chapterId, userId, request));
        return Ok(ApiResponse<string>.Ok("已提交草稿修改任务"));
    }

    /// <summary>
    /// 一键将草稿采用为定稿：FinalText = DraftText，Status 升至 Finalized；保留 DraftText 用于对照。
    /// 若定稿已有内容且未指定 OverrideExisting=true，返回 409，前端应二次确认后重试。
    /// </summary>
    [HttpPost("{chapterId:guid}/adopt-draft")]
    public async Task<ActionResult<ApiResponse<AdoptDraftResponse>>> AdoptDraft(
        Guid projectId,
        Guid chapterId,
        [FromBody] AdoptDraftRequest? request,
        CancellationToken cancellationToken)
    {
        var (response, failureReason) = await _service.AdoptDraftAsync(
            projectId, chapterId, request?.OverrideExisting ?? false, cancellationToken);

        if (response is null && failureReason is null)
        {
            return NotFound(ApiResponse<AdoptDraftResponse>.Fail("Chapter not found"));
        }

        if (failureReason == AdoptDraftFailureReasons.DraftEmpty)
        {
            return BadRequest(ApiResponse<AdoptDraftResponse>.Fail("草稿为空，无法采用"));
        }

        if (failureReason == AdoptDraftFailureReasons.ExistingFinalConflict)
        {
            // 409 + 携带数据，前端可读取 PreviousFinalLength / DraftLength 弹二次确认
            return Conflict(new ApiResponse<AdoptDraftResponse>
            {
                Success = false,
                Data = response,
                ErrorMessage = "定稿已有内容，请确认是否覆盖",
            });
        }

        return Ok(ApiResponse<AdoptDraftResponse>.Ok(response!));
    }

    /// <summary>为单个章节补充缺失的 Conflict / EmotionCurve / MustIncludePoints 计划字段。</summary>
    [HttpPost("{chapterId:guid}/enrich-plan")]
    public ActionResult<ApiResponse<string>> EnrichPlan(Guid projectId, Guid chapterId)
    {
        var userId = CurrentUserId;
        _backgroundJobs.Enqueue<ChapterPlanEnrichJob>(
            job => job.ExecuteByChapterAsync(projectId, chapterId, userId));
        return Ok(ApiResponse<string>.Ok("已提交章节计划补充任务"));
    }
}
